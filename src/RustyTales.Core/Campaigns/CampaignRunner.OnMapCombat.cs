using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Expressions;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;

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
    string TrackName);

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

    private Definition? CombatDefinitionFor(ActiveActor actor)
    {
        if (actor.Combat is Definition explicitCombat)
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

    private bool HasLineOfSightTo(Definition area, int x, int y, AreaLighting? lighting = null)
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

        if (x == _state.X && y == _state.Y)
        {
            return true;
        }

        AreaMap map = Map(area);
        _rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap);
        ActorGrid grid = new(this, area, map, tilemap);
        return GridSearch.CanSee(grid, new GridCell(_state.X, _state.Y), new GridCell(x, y));
    }

    private Facing PrimaryDirectionTo(int x, int y)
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
    public IReadOnlyList<VisibleHostile> VisibleHostiles(Definition? area = null, AreaLighting? lighting = null)
    {
        Definition targetArea = area ?? _state.Area;
        AreaLighting resolvedLighting = lighting ?? EvaluateLighting(targetArea);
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

            bool inSight = HasLineOfSightTo(targetArea, actor.X, actor.Y, resolvedLighting);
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
                primaryTrack.Name));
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

    private Combatant RebuildMonsterCombatant(Definition monster, ActorCombatantMember member)
    {
        Combatant combatant = Combatant.FromMonsterState(_rules, monster, member.Name);
        foreach ((string trackId, TrackValue tv) in member.Tracks)
        {
            combatant.Creature.Tracks[trackId] = new TrackValue { Current = tv.Current, Max = tv.Max };
        }

        combatant.Creature.Conditions.Clear();
        combatant.Creature.Conditions.AddRange(member.Conditions);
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
        member.CastsLeft.Clear();
        foreach ((Definition spell, int left) in combatant.CastsLeft)
        {
            member.CastsLeft[spell] = left;
        }

        member.Defeated = IsCreatureDefeated(combatant.Creature, combatDef, evaluator);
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
        Evaluator evaluator = new(_rules, dice);
        if (IsCharacterDefeated(attacker, combatDef, evaluator))
        {
            facts.Add(new RefusedFact($"{attacker.Name} is unable to fight."));
            return;
        }

        Combatant attackerCombatant = Combatant.FromCharacter(_rules, attacker);
        UseOption? chosenUse = PickWeaponUseForDistance(attackerCombatant, rangedOnly, target.Distance, evaluator, out decimal maxRange);
        if (chosenUse is null)
        {
            if (rangedOnly && maxRange <= 1)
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

        HashSet<string> provoked = [target.Actor.Id];
        ExecutePlayerAttackAgainstHostile(memberIndex, attacker, attackerCombatant, chosenUse, target.Actor, combatDef, dice, facts);

        if (!_state.Ended && !IsAwaitingInput())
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

        Evaluator evaluator = new(_rules, dice);
        HashSet<string> provoked = [];
        bool anyActed = false;

        for (int memberIndex = 1; memberIndex <= _state.Party.Count; memberIndex++)
        {
            if (_state.Ended || IsAwaitingInput())
            {
                break;
            }

            IReadOnlyList<VisibleHostile> currentVisible = VisibleHostiles();
            if (currentVisible.Count == 0)
            {
                break;
            }

            Character attacker = _state.Party[memberIndex - 1];
            Definition? defaultCombat = CombatDefinitionFor(currentVisible[0].Actor);
            if (IsCharacterDefeated(attacker, defaultCombat, evaluator))
            {
                continue;
            }

            Combatant attackerCombatant = Combatant.FromCharacter(_rules, attacker);
            VisibleHostile? target = null;
            UseOption? chosenUse = null;

            if (!string.IsNullOrWhiteSpace(targetToken))
            {
                if (TryResolveHostileTarget(targetToken, currentVisible, out VisibleHostile? explicitTarget, out _))
                {
                    chosenUse = PickWeaponUseForDistance(attackerCombatant, rangedOnly: false, explicitTarget!.Distance, evaluator, out _);
                    if (chosenUse is not null)
                    {
                        target = explicitTarget;
                    }
                }
            }
            else
            {
                foreach (VisibleHostile candidate in currentVisible)
                {
                    if (candidate.Distance == 1 && !CanActorCrossEdge(_state.Area, Map(_state.Area), _state.X, _state.Y, candidate.Direction))
                    {
                        continue;
                    }

                    UseOption? use = PickWeaponUseForDistance(attackerCombatant, rangedOnly: false, candidate.Distance, evaluator, out _);
                    if (use is not null)
                    {
                        target = candidate;
                        chosenUse = use;
                        break;
                    }
                }
            }

            if (target is null || chosenUse is null)
            {
                continue;
            }

            anyActed = true;
            provoked.Add(target.Actor.Id);
            Definition? combatDef = CombatDefinitionFor(target.Actor);
            ExecutePlayerAttackAgainstHostile(memberIndex, attacker, attackerCombatant, chosenUse, target.Actor, combatDef, dice, facts);
        }

        if (!anyActed)
        {
            facts.Add(new RefusedFact("no party member can reach a visible hostile target. Move closer or cast a ranged spell."));
            return;
        }

        if (!_state.Ended && !IsAwaitingInput())
        {
            ResolveHostileActorTurns(provoked, dice, facts);
        }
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

        Combatant casterCombatant = Combatant.FromCharacter(_rules, caster);
        UseOption? spellUse = casterCombatant.Uses.FirstOrDefault(u => u.Spell == spell);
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

        Evaluator evaluator = new(_rules, dice);
        Definition? combatDef = CombatDefinitionFor(target!.Actor);
        if (IsCharacterDefeated(caster, combatDef, evaluator))
        {
            facts.Add(new RefusedFact($"{caster.Name} is unable to cast."));
            return true;
        }

        decimal range = ActionRange(spellUse, casterCombatant.Creature, null, evaluator);
        if (target.Distance > range)
        {
            facts.Add(new RefusedFact($"{target.Actor.Name} is out of range for {spell.Name} (distance {target.Distance}, max range {range})."));
            return true;
        }

        // Spend spell costs (track costs + prepared/slot tracking) just like field spells.
        Creature casterCreature = casterCombatant.Creature;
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

        SyncCharacter(caster, casterCreature);

        HashSet<string> provoked = [target.Actor.Id];
        ExecutePlayerAttackAgainstHostile(memberIndex, caster, casterCombatant, spellUse, target.Actor, combatDef, dice, facts);

        if (!_state.Ended && !IsAwaitingInput())
        {
            ResolveHostileActorTurns(provoked, dice, facts);
        }

        return true;
    }

    private void ExecutePlayerAttackAgainstHostile(
        int memberIndex,
        Character attacker,
        Combatant attackerCombatant,
        UseOption use,
        ActiveActor hostileActor,
        Definition? combatDef,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        ActorCombatantState cState = EnsureHostileState(_state.Area, hostileActor, dice);
        List<ActorCombatantMember> aliveMembers = cState.Members.Where(m => !m.Defeated).ToList();
        if (aliveMembers.Count == 0)
        {
            cState.Defeated = true;
            return;
        }

        string actionTarget = use.Action.Json.TryGetProperty("target", out JsonElement targetEl)
            ? targetEl.GetString()!
            : "enemy";
        bool hitsWholePack = actionTarget is "all_enemies" or "enemy_group" || use.Action.Json.TryGetProperty("area", out _);
        List<ActorCombatantMember> recipients = hitsWholePack ? aliveMembers : [aliveMembers[0]];

        Evaluator evaluator = new(_rules, dice);
        Definition primaryTrack = PrimaryTrackFor(hostileActor);
        Creature attackerCreature = attackerCombatant.Creature;

        List<string> newlyDefeatedNames = [];
        foreach (ActorCombatantMember targetMember in recipients)
        {
            Combatant targetCombatant = RebuildMonsterCombatant(hostileActor.Monster!, targetMember);
            bool wasDefeated = targetMember.Defeated;

            ResolveOnMapAction(
                attackerCreature,
                attacker.Name,
                attackerMemberIndex: memberIndex,
                targetCombatant.Creature,
                targetMember.Name,
                targetMemberIndex: null,
                use,
                primaryTrack,
                evaluator,
                dice,
                facts);

            SyncMemberFromCombatant(targetMember, targetCombatant, combatDef, evaluator);
            if (!wasDefeated && targetMember.Defeated)
            {
                newlyDefeatedNames.Add(targetMember.Name);
            }
        }

        SyncCharacter(attacker, attackerCreature);

        foreach (string slain in newlyDefeatedNames)
        {
            facts.Add(new TextFact($"{slain} is defeated!"));
        }

        if (cState.Members.All(m => m.Defeated))
        {
            cState.Defeated = true;
            HandleHostilePackDefeated(hostileActor, cState, combatDef, dice, facts);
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
    }

    private void ResolveOnMapAction(
        Creature actor,
        string actorName,
        int? attackerMemberIndex,
        Creature target,
        string targetName,
        int? targetMemberIndex,
        UseOption use,
        Definition primaryTrack,
        Evaluator evaluator,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        Definition action = use.Action;
        Scope baseScope = new(actor, target, Use: use.Parameters);
        int before = dice.Rolls.Count;

        CheckResult? check = null;
        if (action.Json.TryGetProperty("check", out _))
        {
            Definition checkDef = _rules.Reference(action, "$.check");
            check = Located(action, "$.check", () => evaluator.Check(checkDef, actor, target));
            List<DiceRoll> checkRolls = dice.Rolls.Skip(before).ToList();
            string outcomeLabel = check.Success
                ? (check.Tier == "success" ? "hits" : $"{check.Tier} hit")
                : "misses";
            facts.Add(new TextFact($"{actorName} uses {use.Name} on {targetName} ({check.Total} vs {check.Target}: {outcomeLabel}).")
            {
                Rolls = checkRolls,
            });
        }
        else
        {
            facts.Add(new TextFact($"{actorName} uses {use.Name} on {targetName}."));
        }

        if (action.Json.TryGetProperty("always", out JsonElement alwaysOps))
        {
            ExecuteOnMapOperations(action, alwaysOps, "$.always", actor, actorName, attackerMemberIndex, target, targetName, targetMemberIndex, use, primaryTrack, check, outer: null, evaluator, dice, facts);
        }

        if (check is not null && action.Json.TryGetProperty("outcomes", out JsonElement outcomes))
        {
            string? matchedKey = outcomes.TryGetProperty(check.Tier, out _)
                ? check.Tier
                : (check.Success && outcomes.TryGetProperty("success", out _) ? "success"
                    : (!check.Success && outcomes.TryGetProperty("failure", out _) ? "failure" : null));
            if (matchedKey is not null)
            {
                ExecuteOnMapOperations(action, outcomes.GetProperty(matchedKey), $"$.outcomes.{matchedKey}", actor, actorName, attackerMemberIndex, target, targetName, targetMemberIndex, use, primaryTrack, check, outer: null, evaluator, dice, facts);
            }
        }
    }

    private void ExecuteOnMapOperations(
        Definition owner,
        JsonElement operations,
        string operationsPath,
        Creature actor,
        string actorName,
        int? actorMemberIndex,
        Creature target,
        string targetName,
        int? targetMemberIndex,
        UseOption use,
        Definition primaryTrack,
        CheckResult? check,
        CheckResult? outer,
        Evaluator evaluator,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        Scope CurrentScope() => new(actor, target, Check: check, Outer: outer, Use: use.Parameters);

        (Creature Recipient, string Name, int? MemberIndex) ResolveRecipient(JsonElement op)
        {
            bool toSelf = op.TryGetProperty("to", out JsonElement toEl) && toEl.GetString() == "self";
            return toSelf ? (actor, actorName, actorMemberIndex) : (target, targetName, targetMemberIndex);
        }

        for (int index = 0; index < operations.GetArrayLength(); index++)
        {
            JsonElement opEl = operations[index];
            string path = $"{operationsPath}[{index}]";
            string op = opEl.GetProperty("op").GetString()!;
            int before = dice.Rolls.Count;

            switch (op)
            {
                case "damage":
                {
                    (Creature recipient, string recipientName, int? memberIdx) = ResolveRecipient(opEl);
                    Definition track = _rules.Reference(owner, $"{path}.track");
                    string? damageType = opEl.TryGetProperty("damage_type", out JsonElement dtEl) ? dtEl.GetString() : null;
                    decimal amount = Located(owner, $"{path}.amount", () => Math.Max(0, evaluator.Evaluate(_rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number));
                    if (damageType is not null && amount > 0)
                    {
                        amount = Located(owner, path, () => evaluator.AdjustDamage(recipient, actor, damageType, amount));
                    }

                    decimal applied = Located(owner, path, () => TrackOperations.Damage(evaluator, recipient, track, amount));
                    decimal left = recipient.Track(track.Id).Current ?? 0;
                    List<DiceRoll> rolls = dice.Rolls.Skip(before).ToList();
                    if (memberIdx is int partyIdx)
                    {
                        facts.Add(new SceneDamageFact(partyIdx, recipientName, track, applied, left, damageType) { Rolls = rolls });
                    }
                    else
                    {
                        string kindSuffix = damageType is null ? string.Empty : $" {damageType}";
                        facts.Add(new TextFact($"{recipientName} takes {applied}{kindSuffix} damage ({Math.Max(0, left)} {track.Name.ToLowerInvariant()} left).")
                        {
                            Rolls = rolls,
                        });
                    }

                    break;
                }
                case "heal":
                {
                    (Creature recipient, string recipientName, int? memberIdx) = ResolveRecipient(opEl);
                    Definition track = _rules.Reference(owner, $"{path}.track");
                    decimal amount = Located(owner, $"{path}.amount", () => Math.Max(0, evaluator.Evaluate(_rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number));
                    decimal applied = Located(owner, path, () => TrackOperations.Heal(evaluator, recipient, track, amount));
                    decimal now = recipient.Track(track.Id).Current ?? 0;
                    List<DiceRoll> rolls = dice.Rolls.Skip(before).ToList();
                    if (memberIdx is int partyIdx)
                    {
                        facts.Add(new SceneHealFact(partyIdx, recipientName, track, applied, now) { Rolls = rolls });
                    }
                    else
                    {
                        facts.Add(new TextFact($"{recipientName} regains {applied} {track.Name.ToLowerInvariant()} ({now}).") { Rolls = rolls });
                    }

                    break;
                }
                case "apply_condition":
                {
                    (Creature recipient, string recipientName, int? memberIdx) = ResolveRecipient(opEl);
                    Definition condition = _rules.Reference(owner, $"{path}.condition");
                    if (!recipient.Conditions.Contains(condition))
                    {
                        recipient.Conditions.Add(condition);
                    }

                    if (memberIdx is int partyIdx)
                    {
                        facts.Add(new SceneConditionFact(partyIdx, recipientName, condition.Name, true));
                    }
                    else
                    {
                        facts.Add(new TextFact($"{recipientName} is afflicted by {condition.Name}."));
                    }

                    break;
                }
                case "remove_condition":
                {
                    (Creature recipient, string recipientName, int? memberIdx) = ResolveRecipient(opEl);
                    Definition condition = _rules.Reference(owner, $"{path}.condition");
                    if (recipient.Conditions.Remove(condition))
                    {
                        if (memberIdx is int partyIdx)
                        {
                            facts.Add(new SceneConditionFact(partyIdx, recipientName, condition.Name, false));
                        }
                        else
                        {
                            facts.Add(new TextFact($"{recipientName} is no longer {condition.Name}."));
                        }
                    }

                    break;
                }
                case "check":
                {
                    Definition nestedCheck = _rules.Reference(owner, $"{path}.check");
                    bool againstSelf = opEl.TryGetProperty("against", out JsonElement agEl) && agEl.GetString() == "self";
                    Creature roller = againstSelf ? actor : target;
                    Creature opponent = againstSelf ? target : actor;
                    CheckResult nestedResult = Located(owner, $"{path}.check", () => evaluator.Check(nestedCheck, roller, opponent));
                    if (opEl.TryGetProperty("outcomes", out JsonElement nestedOutcomes))
                    {
                        string? key = nestedOutcomes.TryGetProperty(nestedResult.Tier, out _)
                            ? nestedResult.Tier
                            : (nestedResult.Success && nestedOutcomes.TryGetProperty("success", out _) ? "success"
                                : (!nestedResult.Success && nestedOutcomes.TryGetProperty("failure", out _) ? "failure" : null));
                        if (key is not null)
                        {
                            ExecuteOnMapOperations(owner, nestedOutcomes.GetProperty(key), $"{path}.outcomes.{key}", actor, actorName, actorMemberIndex, target, targetName, targetMemberIndex, use, primaryTrack, nestedResult, outer: check, evaluator, dice, facts);
                        }
                    }

                    break;
                }
            }
        }
    }

    private void ResolveHostileActorTurns(HashSet<string> provokedActorIds, DiceRoller dice, List<PlayFact> facts)
    {
        AreaMap map = Map(_state.Area);
        _rules.AreaTilemaps.TryGetValue(_state.Area, out ResolvedTilemap? tilemap);
        ActorGrid grid = new(this, _state.Area, map, tilemap);
        IReadOnlyList<ActiveActor> allActors = ActorsInArea();
        HashSet<(int X, int Y)> occupied = allActors.Select(a => (a.X, a.Y)).ToHashSet();
        occupied.Add((_state.X, _state.Y));

        AdvanceHostileActors(grid, map, tilemap, occupied, provokedActorIds, allowNonAggroMovement: false, dice, facts);
    }

    private void AdvanceHostileActors(
        ActorGrid grid,
        AreaMap map,
        ResolvedTilemap? tilemap,
        HashSet<(int X, int Y)> occupied,
        HashSet<string> provokedActorIds,
        bool allowNonAggroMovement,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        AreaLighting lighting = EvaluateLighting();
        Evaluator evaluator = new(_rules, dice);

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

            List<ActorCombatantMember> aliveMembers = cState.Members.Where(m => !m.Defeated).ToList();
            if (aliveMembers.Count == 0)
            {
                cState.Defeated = true;
                continue;
            }

            int dist = Manhattan(_state.X, _state.Y, actor.X, actor.Y);
            bool inSight = HasLineOfSightTo(_state.Area, actor.X, actor.Y, lighting);
            int aggroRange = actor.AggroRange ?? actor.ChaseRange ?? DefaultHostileAggroRange;
            bool engaged = (inSight && dist <= aggroRange) || provokedActorIds.Contains(actor.Id);

            if (!engaged)
            {
                if (!allowNonAggroMovement)
                {
                    continue;
                }

                (int nx, int ny)? idleStep = actor.Movement switch
                {
                    "wander" => StepWanderingActor(actor, map, tilemap, grid, occupied, dice),
                    "patrol" => StepPatrollingActor(actor, grid, occupied),
                    _ => null,
                };
                if (idleStep is (int ix, int iy) && !occupied.Contains((ix, iy)))
                {
                    occupied.Remove((actor.X, actor.Y));
                    occupied.Add((ix, iy));
                    _state.SetActorPosition(_state.Area, actor.Id, ix, iy);
                }

                continue;
            }

            Definition? combatDef = CombatDefinitionFor(actor);
            Definition primaryTrack = PrimaryTrackFor(actor);
            Facing dirFromParty = PrimaryDirectionTo(actor.X, actor.Y);
            bool meleeReachable = dist == 1 && CanActorCrossEdge(_state.Area, map, actor.X, actor.Y, Facings.Turn(dirFromParty, 2));

            // Check if the monster has an attack usable at current distance (melee if adjacent, ranged if in LOS).
            Combatant sampleCombatant = RebuildMonsterCombatant(actor.Monster, aliveMembers[0]);
            UseOption? sampleUse = PickMonsterUseForDistance(sampleCombatant, meleeReachable ? 1 : dist, inSight, meleeReachable, evaluator);

            if (sampleUse is not null)
            {
                foreach (ActorCombatantMember attackerMember in aliveMembers)
                {
                    List<int> livingParty = LivingPartyMemberIndices(combatDef, evaluator);
                    if (livingParty.Count == 0)
                    {
                        break;
                    }

                    int chosenPartyIndex = livingParty.Count == 1
                        ? livingParty[0]
                        : livingParty[(int)dice.Roll(1, livingParty.Count) - 1];
                    Character victim = _state.Party[chosenPartyIndex - 1];
                    Creature victimCreature = victim.ToCreature(victim.Name);

                    Combatant monsterCombatant = RebuildMonsterCombatant(actor.Monster, attackerMember);
                    UseOption? use = PickMonsterUseForDistance(monsterCombatant, meleeReachable ? 1 : dist, inSight, meleeReachable, evaluator);
                    if (use is null)
                    {
                        continue;
                    }

                    if (use.Spell is Definition monsterSpell)
                    {
                        monsterCombatant.Cast(monsterSpell);
                    }

                    ResolveOnMapAction(
                        monsterCombatant.Creature,
                        attackerMember.Name,
                        attackerMemberIndex: null,
                        victimCreature,
                        victim.Name,
                        targetMemberIndex: chosenPartyIndex,
                        use,
                        primaryTrack,
                        evaluator,
                        dice,
                        facts);

                    SyncCharacter(victim, victimCreature);
                    SyncMemberFromCombatant(attackerMember, monsterCombatant, combatDef, evaluator);

                    if (IsCharacterDefeated(victim, combatDef, evaluator))
                    {
                        facts.Add(new TextFact($"{victim.Name} falls!"));
                    }
                }

                if (LivingPartyMemberIndices(combatDef, evaluator).Count == 0)
                {
                    HandleOnMapPartyDefeat(dice, facts);
                    return;
                }
            }
            else if (dist > 1 && actor.Movement != "still")
            {
                // Move 1 step closer toward the party without double-attacking on the same turn.
                List<(int X, int Y)> goals = [];
                foreach (Facing dir in Enum.GetValues<Facing>())
                {
                    (int ax, int ay) = map.StepFrom(_state.X, _state.Y, dir);
                    if (map.Contains(ax, ay)
                        && !occupied.Contains((ax, ay))
                        && CanActorCrossEdge(_state.Area, map, ax, ay, Facings.Turn(dir, 2)))
                    {
                        goals.Add((ax, ay));
                    }
                }

                (int nx, int ny)? step = goals.Count == 0 ? null : StepActorToward(grid, (actor.X, actor.Y), goals, occupied);
                if (step is (int tx, int ty) && !occupied.Contains((tx, ty)))
                {
                    occupied.Remove((actor.X, actor.Y));
                    occupied.Add((tx, ty));
                    _state.SetActorPosition(_state.Area, actor.Id, tx, ty);
                }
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
