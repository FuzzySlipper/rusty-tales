using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Expressions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Campaigns;

/// <summary>Resolved grid simulation clock configuration for an area or campaign.</summary>
public sealed record AreaClock(
    string Mode,
    int TickMs,
    int PartyCooldownTicks,
    int HostileCooldownTicks)
{
    public bool IsPhased => string.Equals(Mode, "phased", StringComparison.Ordinal);
}

public sealed partial class CampaignRunner
{
    private const int DefaultPhasedTickMs = 600;
    private const int DefaultPartyCooldownTicks = 2;
    private const int DefaultHostileCooldownTicks = 3;

    /// <summary>
    /// Resolves the active grid simulation clock for <paramref name="area"/> (or the current area),
    /// falling back from <c>area.clock</c> to <c>campaign.clock</c>, else turn-based (<c>"turn"</c>).
    /// </summary>
    public AreaClock EvaluateClock(Definition? area = null)
    {
        Definition targetArea = area ?? _state.Area;
        if (targetArea.Json.TryGetProperty("clock", out JsonElement areaClock))
        {
            return ReadClock(areaClock);
        }

        if (_state.Campaign.Json.TryGetProperty("clock", out JsonElement campClock))
        {
            return ReadClock(campClock);
        }

        return new AreaClock("turn", DefaultPhasedTickMs, DefaultPartyCooldownTicks, DefaultHostileCooldownTicks);
    }

    private static AreaClock ReadClock(JsonElement clock)
    {
        string mode = clock.TryGetProperty("mode", out JsonElement modeEl) ? modeEl.GetString()! : "turn";
        int tickMs = clock.TryGetProperty("tick_ms", out JsonElement msEl) ? Math.Max(100, msEl.GetInt32()) : DefaultPhasedTickMs;
        int partyCd = clock.TryGetProperty("party_cooldown_ticks", out JsonElement pEl) ? Math.Max(1, pEl.GetInt32()) : DefaultPartyCooldownTicks;
        int hostileCd = clock.TryGetProperty("hostile_cooldown_ticks", out JsonElement hEl) ? Math.Max(1, hEl.GetInt32()) : DefaultHostileCooldownTicks;
        return new AreaClock(mode, tickMs, partyCd, hostileCd);
    }

    /// <summary>Returns <c>campaign.front_row_size</c> when declared, else <see langword="null"/> (all party slots may melee).</summary>
    public int? FrontRowSize()
    {
        if (_state.Campaign.Json.TryGetProperty("front_row_size", out JsonElement frontEl))
        {
            return Math.Max(1, frontEl.GetInt32());
        }

        return null;
    }

    /// <summary>Returns whether the 1-based party slot <paramref name="memberIndex"/> is permitted to make on-map melee attacks.</summary>
    public bool CanMemberMeleeOnMap(int memberIndex)
    {
        return FrontRowSize() is not int front || memberIndex <= front;
    }

    /// <summary>Returns active on-map projectiles currently flying in <paramref name="area"/> (or the current area).</summary>
    public IReadOnlyList<MapProjectile> ProjectilesInArea(Definition? area = null)
    {
        Definition targetArea = area ?? _state.Area;
        return _state.Projectiles.Where(p => p.Area == targetArea).ToList();
    }

    /// <summary>Advances the deterministic phased simulation by <paramref name="count"/> discrete ticks.</summary>
    private void TickSimulation(int count, DiceRoller dice, List<PlayFact> facts)
    {
        int steps = Math.Clamp(count, 1, 100);
        for (int i = 0; i < steps; i++)
        {
            if (_state.Ended || IsAwaitingInput())
            {
                break;
            }

            RunSingleTick(dice, facts);
        }
    }

    private void RunSingleTick(DiceRoller dice, List<PlayFact> facts)
    {
        _state.ElapsedTicks++;
        AreaClock clock = EvaluateClock(_state.Area);

        // 1. Decrement per-member party cooldowns.
        foreach (Character member in _state.Party)
        {
            int cd = _state.CooldownOf(member);
            if (cd > 0)
            {
                _state.SetCooldown(member, cd - 1);
            }
        }

        // 2. Decrement per-hostile actor cooldowns in the current area.
        foreach (ActiveActor actor in ActorsInArea())
        {
            if (actor.Monster is null)
            {
                continue;
            }

            ActorCombatantState? cState = _state.ActorCombatantOf(_state.Area, actor.Id);
            if (cState is null || cState.Defeated)
            {
                continue;
            }

            foreach (ActorCombatantMember member in cState.Members)
            {
                if (!member.Defeated && member.Cooldown > 0)
                {
                    member.Cooldown--;
                }
            }
        }

        // 3. Advance active corridor projectiles 1 tile per tick.
        AdvanceProjectiles(dice, facts);
        if (_state.Ended || IsAwaitingInput())
        {
            return;
        }

        // 4. Advance ready hostile actors (and periodic non-hostile movers).
        if (clock.IsPhased)
        {
            AdvancePhasedActors(clock, dice, facts);
        }
        else
        {
            AdvanceActors(dice, facts);
        }
    }

    private void AdvanceProjectiles(DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.Projectiles.Count == 0)
        {
            return;
        }

        AreaMap map = Map(_state.Area);
        List<MapProjectile> activeHere = _state.Projectiles.Where(p => p.Area == _state.Area).ToList();
        foreach (MapProjectile proj in activeHere)
        {
            if (_state.Ended || IsAwaitingInput())
            {
                break;
            }

            if (!_state.Projectiles.Contains(proj))
            {
                continue;
            }

            if (!CanActorCrossEdge(_state.Area, map, proj.X, proj.Y, proj.Direction))
            {
                facts.Add(new TextFact($"{proj.SourceName}'s shot strikes a barrier."));
                _state.Projectiles.Remove(proj);
                continue;
            }

            (int nx, int ny) = map.StepFrom(proj.X, proj.Y, proj.Direction);
            if (!map.Contains(nx, ny))
            {
                _state.Projectiles.Remove(proj);
                continue;
            }

            if (_rules.AreaTilemaps.TryGetValue(_state.Area, out ResolvedTilemap? tilemap)
                && !IsTilemapCellPassable(_state.Area, tilemap, nx, ny, out _))
            {
                facts.Add(new TextFact($"{proj.SourceName}'s shot strikes an obstacle."));
                _state.Projectiles.Remove(proj);
                continue;
            }

            proj.X = nx;
            proj.Y = ny;
            proj.RangeLeft--;

            if (TryResolveProjectileImpact(proj, dice, facts))
            {
                _state.Projectiles.Remove(proj);
                continue;
            }

            if (proj.RangeLeft <= 0)
            {
                _state.Projectiles.Remove(proj);
            }
        }
    }

    /// <summary>Checks whether stepping into <c>(_state.X, _state.Y)</c> collided with an enemy projectile in flight.</summary>
    private void ResolveProjectilesAtPartyCell(DiceRoller dice, List<PlayFact> facts)
    {
        List<MapProjectile> incoming = _state.Projectiles
            .Where(p => p.Area == _state.Area && !p.FromParty && p.X == _state.X && p.Y == _state.Y)
            .ToList();
        foreach (MapProjectile proj in incoming)
        {
            if (_state.Ended || IsAwaitingInput())
            {
                break;
            }

            if (TryResolveProjectileImpact(proj, dice, facts))
            {
                _state.Projectiles.Remove(proj);
            }
        }
    }

    private bool TryResolveProjectileImpact(MapProjectile proj, DiceRoller dice, List<PlayFact> facts)
    {
        if (!proj.FromParty)
        {
            if (proj.X == _state.X && proj.Y == _state.Y)
            {
                ApplyEnemyProjectileToParty(proj, dice, facts);
                return true;
            }

            return false;
        }

        IReadOnlyList<ActiveActor> occupants = ActorsAt(_state.Area, proj.X, proj.Y);
        ActiveActor? hostileTarget = occupants.FirstOrDefault(a => a.Monster is not null);
        if (hostileTarget is null)
        {
            return false;
        }

        ApplyPartyProjectileToHostile(proj, hostileTarget, dice, facts);
        return true;
    }

    private void ApplyPartyProjectileToHostile(MapProjectile proj, ActiveActor target, DiceRoller dice, List<PlayFact> facts)
    {
        Definition? combatDef = CombatDefinitionFor(target);
        Definition track = PrimaryTrackFor(target);
        ActorCombatantState cState = EnsureHostileState(_state.Area, target, dice);
        ActorCombatantMember? lead = cState.Members.FirstOrDefault(m => !m.Defeated);
        if (lead is null)
        {
            cState.Defeated = true;
            return;
        }

        decimal cur = lead.Tracks.TryGetValue(track.Id, out TrackValue? tv) ? (tv.Current ?? 0) : 0;
        decimal max = tv?.Max ?? cur;
        decimal next = Math.Max(0, cur - proj.Damage);
        lead.Tracks[track.Id] = new TrackValue { Current = next, Max = max };
        facts.Add(new TextFact($"{proj.SourceName}'s shot hits {lead.Name} for {proj.Damage} {proj.DamageType} damage ({next} {track.Name.ToLowerInvariant()} left)."));

        if (next <= 0)
        {
            lead.Defeated = true;
            facts.Add(new TextFact($"{lead.Name} falls!"));
        }

        if (cState.Members.All(m => m.Defeated))
        {
            cState.Defeated = true;
            if (combatDef is not null)
            {
                HandleHostilePackDefeated(target, cState, combatDef, dice, facts);
            }
        }
    }

    private void ApplyEnemyProjectileToParty(MapProjectile proj, DiceRoller dice, List<PlayFact> facts)
    {
        Definition? combatDef = CombatDefinitionFor(null);
        Definition track = combatDef is not null && combatDef.Json.TryGetProperty("track", out _)
            ? _rules.Reference(combatDef, "$.track")
            : _rules.Tracks.Values.First();
        List<int> livingAll = [];
        List<int> livingFront = [];
        for (int i = 0; i < _state.Party.Count; i++)
        {
            Character member = _state.Party[i];
            decimal hp = member.Tracks.TryGetValue(track.Id, out TrackValue? tv) ? (tv.Current ?? 0) : 0;
            if (hp > 0)
            {
                livingAll.Add(i);
                if (CanMemberMeleeOnMap(i + 1))
                {
                    livingFront.Add(i);
                }
            }
        }

        List<int> pool = livingFront.Count > 0 ? livingFront : livingAll;
        if (pool.Count == 0)
        {
            return;
        }

        int chosenIdx = pool.Count == 1 ? pool[0] : pool[(int)dice.Roll(1, pool.Count) - 1];
        Character victim = _state.Party[chosenIdx];
        decimal cur = victim.Tracks.TryGetValue(track.Id, out TrackValue? vtv) ? (vtv.Current ?? 0) : 0;
        decimal max = vtv?.Max ?? cur;
        decimal next = Math.Max(0, cur - proj.Damage);
        victim.Tracks[track.Id] = new TrackValue { Current = next, Max = max };
        facts.Add(new TextFact($"{proj.SourceName}'s shot hits {victim.Name} for {proj.Damage} {proj.DamageType} damage ({next} {track.Name.ToLowerInvariant()} left)."));

        if (next <= 0)
        {
            facts.Add(new TextFact($"{victim.Name} falls!"));
        }

        bool anyLiving = _state.Party.Any(c => (c.Tracks.TryGetValue(track.Id, out TrackValue? t) ? (t.Current ?? 0) : 0) > 0);
        if (!anyLiving)
        {
            HandleOnMapPartyDefeat(dice, facts);
        }
    }

    private bool TrySpawnCorridorProjectile(
        int fromX,
        int fromY,
        int targetX,
        int targetY,
        bool fromParty,
        string sourceName,
        UseOption use,
        Creature shooter,
        int maxRange,
        Evaluator evaluator,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        // Only spawn corridor projectiles along straight cardinal sightlines with distance > 1.
        int dx = targetX - fromX;
        int dy = targetY - fromY;
        if ((dx != 0 && dy != 0) || Math.Abs(dx) + Math.Abs(dy) <= 1)
        {
            return false;
        }

        if (!TryRollProjectileDamage(use, shooter, evaluator, out decimal damage, out string damageType))
        {
            return false;
        }

        Facing dir = dx > 0 ? Facing.East : dx < 0 ? Facing.West : dy > 0 ? Facing.South : Facing.North;
        AreaMap map = Map(_state.Area);
        if (!CanActorCrossEdge(_state.Area, map, fromX, fromY, dir))
        {
            return false;
        }

        (int startX, int startY) = map.StepFrom(fromX, fromY, dir);
        if (!map.Contains(startX, startY))
        {
            return false;
        }

        _state.ProjectileSequence++;
        MapProjectile proj = new()
        {
            Id = $"proj_{_state.ProjectileSequence}",
            Area = _state.Area,
            X = startX,
            Y = startY,
            Direction = dir,
            FromParty = fromParty,
            SourceName = sourceName,
            Damage = damage,
            DamageType = damageType,
            RangeLeft = Math.Max(1, maxRange - 1),
            Sprite = null,
        };

        facts.Add(new TextFact($"{sourceName} fires {use.Name} {Facings.Name(dir)}!"));
        if (TryResolveProjectileImpact(proj, dice, facts))
        {
            return true;
        }

        if (proj.RangeLeft > 0)
        {
            _state.Projectiles.Add(proj);
        }

        return true;
    }

    private bool TryRollProjectileDamage(UseOption use, Creature shooter, Evaluator evaluator, out decimal damage, out string damageType)
    {
        damage = 0;
        damageType = "physical";

        Scope scope = new(shooter, null, use.Parameters);
        if (TryFindDamageOperation(use.Action.Json, out JsonElement dmgOp, out string opPath))
        {
            if (dmgOp.TryGetProperty("damage_type", out JsonElement dtEl) && dtEl.ValueKind == JsonValueKind.String)
            {
                damageType = dtEl.GetString()!;
            }

            if (dmgOp.TryGetProperty("amount", out _))
            {
                decimal rolled = Located(use.Action, $"{opPath}.amount", () =>
                    evaluator.Evaluate(_rules.Expression(use.Action, $"{opPath}.amount"), scope).Number);
                damage = Math.Max(1, Math.Round(rolled, MidpointRounding.AwayFromZero));
                return true;
            }
        }

        if (use.Parameters is not null && use.Parameters.TryGetValue("damage", out CompiledExpression? paramExpr))
        {
            decimal rolled = evaluator.Evaluate(paramExpr, scope).Number;
            damage = Math.Max(1, Math.Round(rolled, MidpointRounding.AwayFromZero));
            return true;
        }

        return false;
    }

    private static bool TryFindDamageOperation(JsonElement actionJson, out JsonElement damageOp, out string opPath)
    {
        if (actionJson.TryGetProperty("always", out JsonElement alwaysEl))
        {
            int idx = 0;
            foreach (JsonElement op in alwaysEl.EnumerateArray())
            {
                if (op.TryGetProperty("op", out JsonElement kind) && kind.GetString() == "damage")
                {
                    damageOp = op;
                    opPath = $"$.always[{idx}]";
                    return true;
                }

                idx++;
            }
        }

        if (actionJson.TryGetProperty("outcomes", out JsonElement outcomesEl))
        {
            foreach (JsonProperty outcome in outcomesEl.EnumerateObject())
            {
                int idx = 0;
                foreach (JsonElement op in outcome.Value.EnumerateArray())
                {
                    if (op.TryGetProperty("op", out JsonElement kind) && kind.GetString() == "damage")
                    {
                        damageOp = op;
                        opPath = $"$.outcomes.{outcome.Name}[{idx}]";
                        return true;
                    }

                    idx++;
                }
            }
        }

        damageOp = default;
        opPath = "";
        return false;
    }

    private void AdvancePhasedActors(AreaClock clock, DiceRoller dice, List<PlayFact> facts)
    {
        IReadOnlyList<ActiveActor> actors = ActorsInArea();
        if (actors.Count == 0)
        {
            return;
        }

        AreaMap map = Map(_state.Area);
        _rules.AreaTilemaps.TryGetValue(_state.Area, out ResolvedTilemap? tilemap);
        ActorGrid grid = new(this, _state.Area, map, tilemap);
        CellOccupancy occupied = new((_state.X, _state.Y), MaxActorsPerCell(_state.Area));
        foreach (ActiveActor actor in actors)
        {
            occupied.Add(actor.X, actor.Y);
        }

        bool idleMoveTick = _state.ElapsedTicks % clock.HostileCooldownTicks == 0;
        AreaLighting lighting = EvaluateLighting();
        AreaMapVisibility mapVisibility = EvaluateMapVisibility(_state.Area, lighting);
        Evaluator evaluator = new(_rules, dice);

        foreach (ActiveActor actor in actors)
        {
            if (_state.Ended || IsAwaitingInput())
            {
                break;
            }

            if (actor.Monster is null)
            {
                if (!idleMoveTick)
                {
                    continue;
                }

                (int nx, int ny)? npcStep = actor.Movement switch
                {
                    "still" when actor.HasSchedule && (actor.X, actor.Y) != (actor.HomeX, actor.HomeY) =>
                        StepActorToward(grid, (actor.X, actor.Y), [(actor.HomeX, actor.HomeY)], occupied),
                    "wander" => StepWanderingActor(actor, map, tilemap, grid, occupied, dice),
                    "patrol" => StepPatrollingActor(actor, grid, occupied),
                    "chase" => StepChasingActor(actor, map, grid, occupied),
                    _ => null,
                };
                if (npcStep is (int tx, int ty) && !occupied.IsBlocked(tx, ty))
                {
                    occupied.Move((actor.X, actor.Y), (tx, ty));
                    _state.SetActorPosition(_state.Area, actor.Id, tx, ty);
                }

                continue;
            }

            ActorCombatantState cState = EnsureHostileState(_state.Area, actor, dice);
            if (cState.Defeated || cState.Members.All(m => m.Defeated))
            {
                cState.Defeated = true;
                continue;
            }

            Definition? combatDef = CombatDefinitionFor(actor);
            if (combatDef is null)
            {
                continue;
            }

            // Hostile only acts when at least one living member has Cooldown == 0.
            bool anyReady = cState.Members.Any(m => !m.Defeated && m.Cooldown <= 0);
            if (!anyReady)
            {
                continue;
            }

            int dist = Manhattan(_state.X, _state.Y, actor.X, actor.Y);
            bool inSight = HasLineOfSightTo(_state.Area, actor.X, actor.Y, lighting, mapVisibility);
            int aggroRange = actor.AggroRange ?? actor.ChaseRange ?? DefaultHostileAggroRange;
            bool engaged = inSight && dist <= aggroRange;

            if (!engaged)
            {
                if (idleMoveTick && actor.Movement is "wander" or "patrol")
                {
                    (int nx, int ny)? idleStep = actor.Movement == "wander"
                        ? StepWanderingActor(actor, map, tilemap, grid, occupied, dice)
                        : StepPatrollingActor(actor, grid, occupied);
                    if (idleStep is (int ix, int iy) && !occupied.IsBlocked(ix, iy))
                    {
                        occupied.Move((actor.X, actor.Y), (ix, iy));
                        _state.SetActorPosition(_state.Area, actor.Id, ix, iy);
                        foreach (ActorCombatantMember member in cState.Members)
                        {
                            if (!member.Defeated)
                            {
                                member.Cooldown = clock.HostileCooldownTicks;
                            }
                        }
                    }
                }

                continue;
            }

            List<Combatant> partySide = _state.Party.Select(c => BuildPartyCombatant(c, combatDef, evaluator)).ToList();
            List<Combatant> enemySide = cState.Members.Select(m => RebuildMonsterCombatant(actor.Monster, m)).ToList();
            Facing dirFromParty = PrimaryDirectionTo(actor.X, actor.Y);
            bool meleeReachable = dist == 1 && CanActorCrossEdge(_state.Area, map, actor.X, actor.Y, Facings.Turn(dirFromParty, 2));

            bool anyAttacked = false;
            for (int i = 0; i < enemySide.Count; i++)
            {
                if (enemySide[i].Defeated || cState.Members[i].Cooldown > 0)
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
                cState.Members[i].Cooldown = clock.HostileCooldownTicks;
                if (use.Spell is Definition monsterSpell)
                {
                    enemySide[i].Cast(monsterSpell);
                }

                // Ranged corridor shot in phased mode spawns a dodgeable MapProjectile!
                if (dist > 1)
                {
                    int shotRange = (int)Math.Max(dist, ActionRange(use, enemySide[i].Creature, null, evaluator));
                    if (TrySpawnCorridorProjectile(
                        actor.X,
                        actor.Y,
                        _state.X,
                        _state.Y,
                        fromParty: false,
                        enemySide[i].DisplayName,
                        use,
                        enemySide[i].Creature,
                        shotRange,
                        evaluator,
                        dice,
                        facts))
                    {
                        continue;
                    }
                }

                // Melee or off-axis attack resolves directly, preferring front-row targets when configured.
                List<Combatant> frontTargets = [];
                for (int pIdx = 0; pIdx < partySide.Count; pIdx++)
                {
                    if (!partySide[pIdx].Defeated && CanMemberMeleeOnMap(pIdx + 1))
                    {
                        frontTargets.Add(partySide[pIdx]);
                    }
                }

                List<Combatant> pool = frontTargets.Count > 0 ? frontTargets : livingParty;
                string actionTarget = use.Action.Json.TryGetProperty("target", out JsonElement tEl) ? tEl.GetString()! : "enemy";
                IReadOnlyList<Combatant>? explicitTargets = actionTarget is "all_enemies" or "enemy_group"
                    || use.Action.Json.TryGetProperty("max_targets", out _)
                    ? null
                    : [pool.Count == 1 ? pool[0] : pool[(int)dice.Roll(1, pool.Count) - 1]];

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

            if (anyAttacked)
            {
                for (int i = 0; i < _state.Party.Count; i++)
                {
                    SyncCharacterFromCombatant(_state.Party[i], partySide[i]);
                }

                for (int i = 0; i < cState.Members.Count; i++)
                {
                    SyncMemberFromCombatant(cState.Members[i], enemySide[i], combatDef, evaluator);
                }
            }
            else if (dist > 1 && actor.Movement != "still")
            {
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
                    occupied.Move((actor.X, actor.Y), (tx, ty));
                    _state.SetActorPosition(_state.Area, actor.Id, tx, ty);
                    int moveCooldown = Math.Max(1, clock.HostileCooldownTicks - 1);
                    foreach (ActorCombatantMember member in cState.Members)
                    {
                        if (!member.Defeated)
                        {
                            member.Cooldown = moveCooldown;
                        }
                    }
                }
            }

            if (LivingPartyMemberIndices(combatDef, evaluator).Count == 0)
            {
                HandleOnMapPartyDefeat(dice, facts);
                return;
            }
        }
    }
}
