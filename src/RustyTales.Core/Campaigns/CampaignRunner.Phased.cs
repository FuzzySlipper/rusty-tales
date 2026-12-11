using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Campaigns;

/// <summary>An area's clock: whether time runs on its own, and the grid beat and cooldowns when it does.</summary>
public sealed record AreaClock(
    string Mode,
    int TickMs,
    int PartyCooldownTicks,
    int HostileCooldownTicks)
{
    public const string RealTime = "real_time";

    /// <summary>Whether game time runs on the clock here, rather than only with commands.</summary>
    public bool IsRealTime => string.Equals(Mode, RealTime, StringComparison.Ordinal);
}

public sealed partial class CampaignRunner
{
    private const int DefaultTickMs = 600;
    private const int DefaultPartyCooldownTicks = 2;
    private const int DefaultHostileCooldownTicks = 3;

    private readonly HashSet<string> _held = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether the player has paused the clock. Pausing holds time: nothing
    /// advances, and the step remainder waits. It is the session's, not the
    /// game's, so saves don't keep it.
    /// </summary>
    public bool Paused { get; set; }

    /// <summary>The continuous inputs held now (<c>hold forward</c>); clock steps see them. Saves don't keep them.</summary>
    public IReadOnlySet<string> HeldInputs => _held;

    /// <summary>The clock step a command taken now applies at: how many steps have run.</summary>
    public long Step => _state.Clock.Step;

    /// <summary>The campaign clock's fixed step: <c>clock.step_ms</c>, else <see cref="KernelClock.DefaultStepMs"/>.</summary>
    public static int StepMsOf(Definition campaign) =>
        campaign.Json.TryGetProperty("clock", out JsonElement clock) && clock.TryGetProperty("step_ms", out JsonElement stepMs) && stepMs.GetInt32() >= 1
            ? stepMs.GetInt32()
            : KernelClock.DefaultStepMs;

    /// <summary>
    /// Resolves the active clock for <paramref name="area"/> (or the current area),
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

        return new AreaClock("turn", DefaultTickMs, DefaultPartyCooldownTicks, DefaultHostileCooldownTicks);
    }

    private static AreaClock ReadClock(JsonElement clock)
    {
        string mode = clock.TryGetProperty("mode", out JsonElement modeEl) ? modeEl.GetString()! : "turn";
        int tickMs = clock.TryGetProperty("tick_ms", out JsonElement msEl) ? Math.Max(1, msEl.GetInt32()) : DefaultTickMs;
        int partyCd = clock.TryGetProperty("party_cooldown_ticks", out JsonElement pEl) ? Math.Max(1, pEl.GetInt32()) : DefaultPartyCooldownTicks;
        int hostileCd = clock.TryGetProperty("hostile_cooldown_ticks", out JsonElement hEl) ? Math.Max(1, hEl.GetInt32()) : DefaultHostileCooldownTicks;
        return new AreaClock(mode, tickMs, partyCd, hostileCd);
    }

    /// <summary>
    /// Advances game time by <paramref name="deltaMs"/>: runs every whole clock
    /// step it completes, each through the registered domains' clock phases with
    /// dice keyed by the step's index. Time doesn't run while paused, while the
    /// game waits on the player, in a turn-based area, or once the game ends.
    /// </summary>
    public List<PlayFact> Advance(int deltaMs, ITalesRandom random)
    {
        List<PlayFact> facts = [];
        if (Paused)
        {
            return facts;
        }

        _state.Clock.Advance(deltaMs, ClockBlocked, index => RunClockStep(index, random, facts));
        return facts;
    }

    private bool ClockBlocked() => _state.Ended || IsAwaitingInput() || !EvaluateClock(_state.Area).IsRealTime;

    private void RunClockStep(long index, ITalesRandom random, List<PlayFact> facts)
    {
        using ITalesRandomStream stream = random.CreateScoped(_state.Seed, $"tales.clock.{index}");
        DiceRoller dice = new(random, stream);
        CampaignContext context = new(this, dice, facts);
        ClockTick tick = new(index, _state.Clock.StepMs, _held);
        foreach (ClockStep step in _rules.Domains.ClockSteps)
        {
            if (_state.Ended || IsAwaitingInput())
            {
                break;
            }

            step.Run(context, tick);
        }

        RecordExploredCells();
        Domains.Tactics.PartyFormation.Settle(_rules, _state);
    }

    /// <summary>The grid beat, run by the grid world's clock step when <paramref name="tick"/> ends on the area's tick_ms.</summary>
    internal void GridBeat(ClockTick tick, DiceRoller dice, List<PlayFact> facts)
    {
        AreaClock clock = EvaluateClock(_state.Area);
        if (clock.IsRealTime && tick.Ends(clock.TickMs))
        {
            RunSingleTick(dice, facts);
        }
    }

    /// <summary>
    /// The clock's own commands, which aren't game commands and don't use a
    /// command's dice: <c>wait</c>, <c>pause</c>, <c>resume</c>, <c>hold</c>,
    /// <c>release</c> and, in a real-time area, <c>tick</c>. Null when
    /// <paramref name="command"/> is none of them.
    /// </summary>
    private List<PlayFact>? ClockCommand(string command, ITalesRandom random)
    {
        string[] words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
        {
            return null;
        }

        switch (words[0].ToLowerInvariant())
        {
            case "wait":
                if (words.Length != 2 || ParseDuration(words[1]) is not int waitMs)
                {
                    return [new RefusedFact("Usage: wait <duration>, such as wait 500ms or wait 1.2s.")];
                }

                return Wait(waitMs, random);
            case "tick" when EvaluateClock(_state.Area).IsRealTime:
                int beats = 1;
                if (words.Length > 2 || (words.Length == 2 && (!int.TryParse(words[1], out beats) || beats < 1)))
                {
                    return [new RefusedFact("Usage: tick [n] runs the clock to the n-th next grid beat.")];
                }

                return Wait(MillisecondsToBeat(beats), random);
            case "pause" when words.Length == 1:
                Paused = true;
                return [];
            case "resume" when words.Length == 1:
                Paused = false;
                return [];
            case "hold":
                if (words.Length != 2)
                {
                    return [new RefusedFact("Usage: hold <input>, such as hold forward; release <input> lets go.")];
                }

                _held.Add(words[1].ToLowerInvariant());
                return [];
            case "release":
                if (words.Length > 2)
                {
                    return [new RefusedFact("Usage: release <input>, or release alone to let go of everything held.")];
                }

                if (words.Length == 1)
                {
                    _held.Clear();
                }
                else
                {
                    _held.Remove(words[1].ToLowerInvariant());
                }

                return [];
            default:
                return null;
        }
    }

    /// <summary>
    /// Whether <paramref name="command"/> passes game time (<c>wait</c>, or <c>tick</c>
    /// in a real-time area). A recorder keeps the steps it runs rather than its
    /// words, since a host's own time may have left part of a step before it.
    /// </summary>
    public bool PassesTime(string command)
    {
        if (_state.Ended || _state.PendingCombat is not null)
        {
            return false;
        }

        string[] words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return words.Length > 0
            && (words[0].Equals("wait", StringComparison.OrdinalIgnoreCase)
                || (words[0].Equals("tick", StringComparison.OrdinalIgnoreCase) && EvaluateClock(_state.Area).IsRealTime));
    }

    private List<PlayFact> Wait(int ms, ITalesRandom random)
    {
        if (!EvaluateClock(_state.Area).IsRealTime)
        {
            return [new RefusedFact("Time passes here only with commands: this area's clock is turn-based.")];
        }

        if (Paused)
        {
            return [new TextFact("The clock is paused; no time passes. Resume it with resume.")];
        }

        return Advance(ms, random);
    }

    /// <summary>How long until the <paramref name="beats"/>-th next grid beat in this area.</summary>
    private int MillisecondsToBeat(int beats)
    {
        int tickMs = EvaluateClock(_state.Area).TickMs;
        KernelClock clock = _state.Clock;
        long next = ((clock.ElapsedMs / tickMs) + beats) * tickMs;
        return (int)Math.Min(int.MaxValue, next - clock.ElapsedMs - clock.RemainderMs);
    }

    /// <summary>A duration in whole milliseconds: <c>500ms</c>, <c>1.2s</c>, <c>2s</c>. Null when it isn't one.</summary>
    public static int? ParseDuration(string text)
    {
        if (text.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
        {
            return int.TryParse(text[..^2], NumberStyles.None, CultureInfo.InvariantCulture, out int ms) ? ms : null;
        }

        if (text.EndsWith('s') || text.EndsWith('S'))
        {
            if (!decimal.TryParse(text[..^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal seconds))
            {
                return null;
            }

            decimal ms = seconds * 1000m;
            return ms == decimal.Truncate(ms) && ms <= int.MaxValue ? (int)ms : null;
        }

        return null;
    }

    /// <summary>Which line of the formation board <paramref name="member"/> stands on, counted back from its leading edge (0 is the first), or null when the campaign names no formation.</summary>
    public int? FormationRow(Character member) => Domains.Tactics.PartyFormation.RowOf(this, member);

    /// <summary>How many party members who can be struck stand straight ahead of <paramref name="member"/> on the formation board (the reach cast), or null when the campaign names no formation.</summary>
    public int? FormationDepth(Character member) => Domains.Tactics.PartyFormation.DepthOf(this, member);

    /// <summary>Returns whether the 1-based party slot <paramref name="memberIndex"/> is permitted to make on-map melee attacks: nobody who can be struck stands ahead of it in the formation (the reach cast), or there is no formation.</summary>
    public bool CanMemberMeleeOnMap(int memberIndex)
    {
        return FormationDepth(_state.Party[memberIndex - 1]) is not int depth || depth == 0;
    }

    /// <summary>Returns active on-map projectiles currently flying in <paramref name="area"/> (or the current area).</summary>
    public IReadOnlyList<MapProjectile> ProjectilesInArea(Definition? area = null)
    {
        Definition targetArea = area ?? _state.Area;
        return _state.Projectiles.Where(p => p.Area == targetArea).ToList();
    }

    /// <summary>Passes <paramref name="count"/> grid turns in a turn-based area: <c>tick [n]</c>. A real-time area runs them on the clock instead.</summary>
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
        if (clock.IsRealTime)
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

    private static UseOption BuildProjectileUse(MapProjectile proj) =>
        new(
            proj.Action,
            proj.UseName,
            proj.Parameters,
            Spell: proj.Spell,
            FromItem: proj.FromItem,
            ParameterSources: proj.ParameterSources);

    private void ApplyPartyProjectileToHostile(MapProjectile proj, ActiveActor target, DiceRoller dice, List<PlayFact> facts)
    {
        Definition? combatDef = CombatDefinitionFor(target);
        if (combatDef is null)
        {
            return;
        }

        UseOption use = BuildProjectileUse(proj);
        if (proj.ShooterCharacter is Character shooter)
        {
            int currentSlot = _state.Party.IndexOf(shooter);
            if (currentSlot >= 0)
            {
                ExecutePlayerActionAgainstHostile(currentSlot + 1, use, target, combatDef, appliedThisTurn: [], dice, facts);
                return;
            }

            // Shooter left the active party mid-flight: still resolve using the original shooter character & launched use.
            ActorCombatantState cState = EnsureHostileState(_state.Area, target, dice);
            if (cState.Members.All(m => m.Defeated))
            {
                cState.Defeated = true;
                return;
            }

            Evaluator evaluator = new(_rules, dice);
            Combatant detachedShooter = BuildPartyCombatant(shooter, combatDef, evaluator);
            List<Combatant> enemySide = cState.Members.Select(m => RebuildMonsterCombatant(target.Monster!, m)).ToList();
            IReadOnlyList<CombatFact> combatFacts = CombatRunner.ExecuteOnMapAction(
                _rules,
                combatDef,
                detachedShooter,
                use,
                explicitTargets: null,
                [detachedShooter],
                enemySide,
                dice);
            SyncCharacterFromCombatant(shooter, detachedShooter);
            for (int i = 0; i < cState.Members.Count; i++)
            {
                SyncMemberFromCombatant(cState.Members[i], enemySide[i], combatDef, evaluator);
            }

            EmitCombatFacts(combatFacts, facts);
            if (cState.Members.All(m => m.Defeated))
            {
                cState.Defeated = true;
                HandleHostilePackDefeated(target, cState, combatDef, dice, facts);
            }

            return;
        }

        if (_state.Party.Count > 0)
        {
            ExecutePlayerActionAgainstHostile(1, use, target, combatDef, appliedThisTurn: [], dice, facts);
        }
    }

    private void ApplyEnemyProjectileToParty(MapProjectile proj, DiceRoller dice, List<PlayFact> facts)
    {
        Definition? combatDef = CombatDefinitionFor(null);
        if (combatDef is null)
        {
            return;
        }

        Evaluator evaluator = new(_rules, dice);
        List<Combatant> partySide = _state.Party.Select(c => BuildPartyCombatant(c, combatDef, evaluator)).ToList();
        List<Combatant> livingParty = partySide.Where(p => !p.Defeated).ToList();
        if (livingParty.Count == 0)
        {
            return;
        }

        List<Combatant> frontTargets = [];
        for (int pIdx = 0; pIdx < partySide.Count; pIdx++)
        {
            if (!partySide[pIdx].Defeated && CanMemberMeleeOnMap(pIdx + 1))
            {
                frontTargets.Add(partySide[pIdx]);
            }
        }

        List<Combatant> pool = frontTargets.Count > 0 ? frontTargets : livingParty;
        Combatant? shooter = RebuildEnemyProjectileShooter(proj);
        if (shooter is null)
        {
            return;
        }

        UseOption use = BuildProjectileUse(proj);
        string actionTarget = use.Action.Json.TryGetProperty("target", out JsonElement tEl) ? tEl.GetString()! : "enemy";
        IReadOnlyList<Combatant>? explicitTargets = actionTarget is "all_enemies" or "enemy_group"
            || use.Action.Json.TryGetProperty("max_targets", out _)
            ? null
            : [pool.Count == 1 ? pool[0] : pool[(int)dice.Roll(1, pool.Count) - 1]];

        List<Combatant> enemySide = [shooter];
        IReadOnlyList<CombatFact> impactFacts = CombatRunner.ExecuteOnMapAction(
            _rules,
            combatDef,
            shooter,
            use,
            explicitTargets,
            partySide,
            enemySide,
            dice);
        EmitCombatFacts(impactFacts, facts);

        for (int i = 0; i < _state.Party.Count; i++)
        {
            SyncCharacterFromCombatant(_state.Party[i], partySide[i]);
        }

        if (LivingPartyMemberIndices(combatDef, evaluator).Count == 0)
        {
            HandleOnMapPartyDefeat(dice, facts);
        }
    }

    private Combatant? RebuildEnemyProjectileShooter(MapProjectile proj)
    {
        if (proj.ShooterActorId is not null
            && proj.ShooterMonster is not null
            && _state.ActorCombatantOf(proj.Area, proj.ShooterActorId) is ActorCombatantState cState
            && proj.ShooterMemberSlot is int slot
            && slot >= 0
            && slot < cState.Members.Count)
        {
            Combatant rebuilt = RebuildMonsterCombatant(proj.ShooterMonster, cState.Members[slot]);
            // Even if the shooter fell after firing, its mid-air bolt still resolves as an active projectile.
            rebuilt.Defeated = false;
            return rebuilt;
        }

        if (proj.ShooterMonster is not null)
        {
            return Combatant.FromMonsterState(_rules, proj.ShooterMonster, proj.SourceName);
        }

        return null;
    }

    private bool TrySpawnCorridorProjectile(
        int fromX,
        int fromY,
        int targetX,
        int targetY,
        bool fromParty,
        string sourceName,
        UseOption use,
        int maxRange,
        Character? shooterCharacter,
        string? shooterActorId,
        int? shooterMemberSlot,
        Definition? shooterMonster,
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
            Action = use.Action,
            UseName = use.Name,
            Spell = use.Spell,
            FromItem = use.FromItem,
            Parameters = new Dictionary<string, CompiledExpression>(use.Parameters, StringComparer.Ordinal),
            ParameterSources = use.ParameterSources is not null
                ? new Dictionary<string, ParameterSource>(use.ParameterSources, StringComparer.Ordinal)
                : new Dictionary<string, ParameterSource>(StringComparer.Ordinal),
            ShooterCharacter = shooterCharacter,
            ShooterActorId = shooterActorId,
            ShooterMemberSlot = shooterMemberSlot,
            ShooterMonster = shooterMonster,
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
            bool hasTimedOrPeriodic = cState.Members.Any(m => !m.Defeated && HasCombatTurnCondition(m.State.Conditions, m.State.ConditionRounds));

            if (!engaged && !hasTimedOrPeriodic)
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
            bool[] tookTurn = new bool[enemySide.Count];
            bool[] canAct = new bool[enemySide.Count];

            // Start-of-turn condition lifecycle (`each_turn`, `rounds_end: "turn_start"`, `prevents_actions`) for every ready member.
            for (int i = 0; i < enemySide.Count; i++)
            {
                if (enemySide[i].Defeated || cState.Members[i].Cooldown > 0)
                {
                    continue;
                }

                tookTurn[i] = true;
                (bool memberCanAct, IReadOnlyList<CombatFact> startFacts) = CombatRunner.BeginOnMapTurn(
                    _rules,
                    combatDef,
                    enemySide[i],
                    partySide,
                    enemySide,
                    dice);
                EmitCombatFacts(startFacts, facts);
                canAct[i] = memberCanAct && !enemySide[i].Defeated;
                if (!canAct[i] && !enemySide[i].Defeated)
                {
                    // Prevented from acting (e.g. paralyzed/asleep): consume this turn opportunity cleanly.
                    cState.Members[i].Cooldown = clock.HostileCooldownTicks;
                }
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
            if (engaged && anyCanAct)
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
                    cState.Members[i].Cooldown = clock.HostileCooldownTicks;
                    if (use.Spell is Definition monsterSpell)
                    {
                        enemySide[i].Cast(monsterSpell);
                    }

                    // Ranged corridor shot in a real-time area spawns a dodgeable MapProjectile that resolves via ExecuteOnMapAction at impact.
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
                            shotRange,
                            shooterCharacter: null,
                            shooterActorId: actor.Id,
                            shooterMemberSlot: i,
                            shooterMonster: actor.Monster,
                            dice,
                            facts))
                        {
                            // Sync partySide in case the projectile resolved immediately.
                            partySide = _state.Party.Select(c => BuildPartyCombatant(c, combatDef, evaluator)).ToList();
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

                if (!anyAttacked && dist > 1 && actor.Movement != "still")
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
                        occupied.Move((curX, curY), (tx, ty));
                        (curX, curY) = (tx, ty);
                        _state.SetActorPosition(_state.Area, actor.Id, tx, ty);
                        int moveCooldown = Math.Max(1, clock.HostileCooldownTicks - 1);
                        for (int i = 0; i < cState.Members.Count; i++)
                        {
                            if (!cState.Members[i].Defeated && canAct[i])
                            {
                                cState.Members[i].Cooldown = moveCooldown;
                            }
                        }
                    }
                }
            }
            // Ensure any member that ran timed/periodic condition lifecycle consumes a hostile cadence
            // even if it was unengaged, stationary, or blocked from moving.
            if (hasTimedOrPeriodic)
            {
                for (int i = 0; i < cState.Members.Count; i++)
                {
                    if (tookTurn[i] && !enemySide[i].Defeated && cState.Members[i].Cooldown <= 0)
                    {
                        cState.Members[i].Cooldown = clock.HostileCooldownTicks;
                    }
                }
            }

            // End-of-turn condition lifecycle (`end_of_turn` periodic effects & timed duration countdowns).
            for (int i = 0; i < enemySide.Count; i++)
            {
                if (!tookTurn[i] || enemySide[i].Defeated)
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

        SyncWeightedTriggers(_state.Area, dice, facts);
    }
}
