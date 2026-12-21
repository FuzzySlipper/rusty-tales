using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Random;
using RustyTales.Core.Rules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// A body's members: who a hit lands on, who falls, and when a body is defeated. The party
/// body's members are the party; another body's are the monsters its placement names, each
/// with lasting state saved with the body. A body with no members acts as itself.
/// </summary>
internal sealed partial class TacticalWorld
{
    /// <summary>Whether <paramref name="id"/> was defeated in this area: it is never placed again.</summary>
    private bool Defeated(string id) => _state.Defeated.TryGetValue(Area.QualifiedId, out SortedSet<string>? defeated) && defeated.Contains(id);

    /// <summary>
    /// Gives each placed body's members that have no state yet (just placed, or newly named
    /// by its placement) a fresh start from their monster: tracks rolled from a stream keyed
    /// by area, body and member, so a member is the same however it came to be mustered.
    /// With a formation, a member without a position takes the first free one in its fill order.
    /// </summary>
    private void Muster()
    {
        foreach (TacticalBody body in _bodies.Values)
        {
            foreach (MemberPlacement member in PlacementOf(body).Members.Where(member => !body.Members.ContainsKey(member.Id)))
            {
                DiceRoller dice = _context.Dice.Keyed(Campaign.Seed, $"tactics.member:{Area.QualifiedId}:{body.Id}:{member.Id}");
                Combatant built = Combatant.FromMonster(_context.Rules, (Definition)member.Monster, member.Name, new Evaluator(_context.Rules, dice));
                body.Members[member.Id] = new BodyMember { Name = member.Name, State = built.Creature.Durable };
            }

            if (PlacementOf(body).Formation is IDefinition formation)
            {
                List<string> free = FormationShape.Read(_context.Definitions, formation).Fill.Where(position => !body.Places.ContainsValue(position)).ToList();
                foreach (MemberPlacement member in PlacementOf(body).Members.Where(member => !body.Places.ContainsKey(member.Id) && free.Count > 0))
                {
                    body.Places[member.Id] = free[0];
                    free.RemoveAt(0);
                }
            }
        }
    }

    /// <summary>The position each member of <paramref name="body"/> holds in the formation its placement names, by member ID; empty when it names none.</summary>
    internal IReadOnlyDictionary<string, string> PlacesOf(TacticalBody body) => body.Places;

    /// <summary>
    /// The creature <paramref name="actor"/>'s expressions read as self: a party member's, a
    /// monster member's own (over its saved state), or none for a body acting as itself.
    /// </summary>
    internal Creature? SelfOf(Actor actor)
    {
        if (actor.Member is not null)
        {
            return actor.Member.ToCreature();
        }

        if (actor.Fighter is not BodyMember fighter)
        {
            return null;
        }

        MemberPlacement named = PlacementOf(actor.Body).Members.First(entry => entry.Id == actor.Id);
        return Combatant.FromMonsterState(_context.Rules, (Definition)named.Monster, fighter.Name, fighter.State).Creature;
    }

    /// <summary>The creature the actor <paramref name="creature"/> names reads as self, or null when none here has one.</summary>
    internal Creature? SelfOf(string creature) => FindActor(creature, ordered: false).Actor is Actor actor ? SelfOf(actor) : null;

    /// <summary>
    /// Runs <paramref name="operations"/>' operations on the member <paramref name="creature"/>
    /// names, for a native domain or a script (<see cref="DomainContext.RunOperations"/>): a party
    /// member, or a monster member by ID. One they leave down falls, as a hit's would. Returns
    /// why they can't run, or null when they ran.
    /// </summary>
    public string? Operate(string creature, Definition operations)
    {
        (Actor? actor, string? why) = FindActor(creature, ordered: false);
        if (actor is null)
        {
            return why;
        }

        bool down;
        if (actor.Member is Character member)
        {
            down = _context.RunOperations(operations, "$.operations", member, null);
        }
        else if (actor.Fighter is BodyMember fighter)
        {
            MemberPlacement named = PlacementOf(actor.Body).Members.First(entry => entry.Id == actor.Id);
            down = _context.RunOperations(operations, "$.operations", (Definition)named.Monster, fighter);
        }
        else
        {
            return $"{actor.Name} acts as a body, with no member to run operations on.";
        }

        if (down)
        {
            Fall(actor, null);
        }

        return null;
    }

    /// <summary>
    /// <paramref name="struck"/> is hit by <paramref name="source"/> (a timed action or a
    /// projectile event): its hit operations run on the member struck, then its on_hit
    /// event, with <see cref="TacticsTargeting.Struck"/> naming the body struck. The blow
    /// comes from the world point <paramref name="from"/> (<see cref="BlowFrom"/>). The member
    /// struck is the blow's cast through the body's formation board
    /// (<see cref="StruckMember(TacticalBody, BoardPoint)"/>); without one, its first standing
    /// member, in the order the body lists them. A monster member the hit leaves down falls,
    /// and when the last falls the body is defeated.
    /// </summary>
    private void Hit(TacticalBody struck, Definition source, Actor? by, long? projectile, BoardPoint from) =>
        HitActor(struck, StruckMember(struck, from), source, by, projectile);

    /// <summary>Applies <paramref name="source"/>'s hit operations to one specific <paramref name="hitActor"/> of <paramref name="struck"/>, then runs <c>on_hit</c>.</summary>
    private void HitActor(TacticalBody struck, Actor? hitActor, Definition source, Actor? by, long? projectile)
    {
        BodyPlacement placement = PlacementOf(struck);
        Character? member = hitActor?.Member;
        Actor? fighter = hitActor?.Fighter is not null ? hitActor : null;
        string? memberName = member?.Name ?? (fighter is not null && placement.Members.Count > 1 ? fighter.Name : null);
        _context.Emit(new BodyHitFact(Area.QualifiedId, struck.Id, placement.Name, memberName, by?.Body.Id, by?.Id, by?.Name, source.QualifiedId, projectile, struck.X, struck.Y, NowMs));
        if (placement.ActorId is string linkedActor && by is not null && PlacementOf(by.Body).Party)
        {
            _context.Emit(new FaultFact("attack", Area.QualifiedId, struck.X, struck.Y, $"actor:{linkedActor}", linkedActor, []));
        }
        ProvokeAround(struck, by);
        bool fell = false;
        decimal damageDealt = 0m;
        if (hitActor is not null && source.Json.TryGetProperty("combat_action", out _))
        {
            (fell, damageDealt) = ResolveCombatActionHit(struck, placement, hitActor, source, by);
            if (fell)
            {
                Fall(hitActor, by);
            }
        }
        else if (source.Json.TryGetProperty("hit", out _))
        {
            decimal hpBefore = CurrentPrimaryTrack(hitActor);
            if (member is not null)
            {
                if (_context.RunOperations(source, "$.hit", member, null))
                {
                    fell = true;
                    Fall(hitActor!, by);
                }
            }
            else if (fighter is not null)
            {
                MemberPlacement named = placement.Members.First(entry => entry.Id == fighter.Id);
                if (_context.RunOperations(source, "$.hit", (Definition)named.Monster, fighter.Fighter!))
                {
                    fell = true;
                    Fall(fighter, by);
                }
            }

            damageDealt = Math.Max(0m, hpBefore - CurrentPrimaryTrack(hitActor));
        }

        if (!fell && damageDealt > 0 && hitActor is not null && !Over && _bodies.ContainsKey(struck.Id))
        {
            HandleMemberDamaged(struck, placement, hitActor, by, damageDealt);
        }

        if (source.Json.TryGetProperty("on_hit", out _))
        {
            string? before = _state.Struck;
            _state.Struck = struck.Id;
            try
            {
                _context.RunChain((Definition)_context.Definitions.Reference(source, "$.on_hit"));
            }
            finally
            {
                _state.Struck = before;
            }
        }
    }

    /// <summary>Area strike on <paramref name="struck"/>: hits every standing member of the body, then runs <c>on_hit</c> once for the body.</summary>
    private void HitArea(TacticalBody struck, Definition source, Actor? by)
    {
        BodyPlacement placement = PlacementOf(struck);
        ProvokeAround(struck, by);
        List<Actor> standing = ActorsOf(struck).Where(actor => (actor.Member is not null || actor.Fighter is not null) && !Down(actor)).ToList();
        if (standing.Count == 0)
        {
            HitActor(struck, null, source, by, null);
            return;
        }

        foreach (Actor hitActor in standing)
        {
            if (Over || !_bodies.ContainsKey(struck.Id))
            {
                break;
            }

            Character? member = hitActor.Member;
            Actor? fighter = hitActor.Fighter is not null ? hitActor : null;
            string? memberName = member?.Name ?? (fighter is not null && placement.Members.Count > 1 ? fighter.Name : null);
            _context.Emit(new BodyHitFact(Area.QualifiedId, struck.Id, placement.Name, memberName, by?.Body.Id, by?.Id, by?.Name, source.QualifiedId, null, struck.X, struck.Y, NowMs));
            bool fell = false;
            decimal damageDealt = 0m;
            if (source.Json.TryGetProperty("combat_action", out _))
            {
                (fell, damageDealt) = ResolveCombatActionHit(struck, placement, hitActor, source, by);
                if (fell)
                {
                    Fall(hitActor, by);
                }
            }
            else if (source.Json.TryGetProperty("hit", out _))
            {
                decimal hpBefore = CurrentPrimaryTrack(hitActor);
                if (member is not null)
                {
                    if (_context.RunOperations(source, "$.hit", member, null))
                    {
                        fell = true;
                        Fall(hitActor, by);
                    }
                }
                else if (fighter is not null)
                {
                    MemberPlacement named = placement.Members.First(entry => entry.Id == fighter.Id);
                    if (_context.RunOperations(source, "$.hit", (Definition)named.Monster, fighter.Fighter!))
                    {
                        fell = true;
                        Fall(fighter, by);
                    }
                }

                damageDealt = Math.Max(0m, hpBefore - CurrentPrimaryTrack(hitActor));
            }

            if (!fell && damageDealt > 0 && !Over && _bodies.ContainsKey(struck.Id))
            {
                HandleMemberDamaged(struck, placement, hitActor, by, damageDealt);
            }
        }

        if (!Over && _bodies.ContainsKey(struck.Id) && source.Json.TryGetProperty("on_hit", out _))
        {
            string? before = _state.Struck;
            _state.Struck = struck.Id;
            try
            {
                _context.RunChain((Definition)_context.Definitions.Reference(source, "$.on_hit"));
            }
            finally
            {
                _state.Struck = before;
            }
        }
    }

    private (bool Down, decimal DamageDealt) ResolveCombatActionHit(TacticalBody struck, BodyPlacement placement, Actor hitActor, Definition source, Actor? by)
    {
        Definition combatAction = (Definition)_context.Definitions.Reference(source, "$.combat_action");
        Creature? attackerCreature = by is not null ? SelfOf(by) : null;
        if (attackerCreature is null && by is not null)
        {
            // Body acting as itself: fall back to its first standing member if it has any.
            Actor? firstMember = ActorsOf(by.Body).FirstOrDefault(a => (a.Member is not null || a.Fighter is not null) && !Down(a));
            if (firstMember is not null)
            {
                attackerCreature = SelfOf(firstMember);
            }
        }

        // If still no creature (e.g. trap projectile), use defender as attacker fallback so expressions never throw null.
        attackerCreature ??= SelfOf(hitActor);
        if (attackerCreature is null)
        {
            return (false, 0m);
        }

        ItemCopy? weapon = ResolveWeaponCopy(by, source);
        Character? defenderChar = hitActor.Member;
        Definition? defenderMonster = null;
        BodyMember? defenderFighter = null;
        if (hitActor.Fighter is BodyMember bm)
        {
            MemberPlacement named = placement.Members.First(entry => entry.Id == hitActor.Id);
            defenderMonster = (Definition)named.Monster;
            defenderFighter = bm;
        }

        return _context.RunCombatAction(combatAction, attackerCreature, by?.Member, weapon, defenderChar, defenderMonster, defenderFighter);
    }

    private ItemCopy? ResolveWeaponCopy(Actor? by, Definition source)
    {
        if (by?.Member is not Character member)
        {
            return null;
        }

        ItemCopy? activeItem = null;
        bool hasActiveSlot = HotbarDomain.ResolveActiveSlot(_context.Rules, _context.Campaign, member, out activeItem) is not null && activeItem is not null;

        if (source.Json.TryGetProperty("uses", out System.Text.Json.JsonElement usesEl) && usesEl.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            string tag = usesEl.GetString()!;
            if (hasActiveSlot && _context.Rules.HasTag(activeItem!.Item, tag))
            {
                return activeItem;
            }

            for (int i = 0; i < member.Equipment.Count; i++)
            {
                if (_context.Rules.HasTag(member.Equipment[i], tag))
                {
                    return member.Equipment.CopyAt(i);
                }
            }
        }

        if (hasActiveSlot)
        {
            return activeItem;
        }

        for (int i = 0; i < member.Equipment.Count; i++)
        {
            if (member.Equipment[i].Json.TryGetProperty("kind", out System.Text.Json.JsonElement kindEl) && kindEl.GetString() == "weapon")
            {
                return member.Equipment.CopyAt(i);
            }
        }

        return null;
    }

    private decimal CurrentPrimaryTrack(Actor? actor)
    {
        if (actor is null)
        {
            return 0m;
        }

        Creature? creature = SelfOf(actor);
        return creature is null ? 0m : new Evaluator(_context.Rules, null).TrackCurrent(creature, _context.PrimaryTrack);
    }

    private void HandleMemberDamaged(TacticalBody struck, BodyPlacement placement, Actor hitActor, Actor? by, decimal damageDealt)
    {
        if (damageDealt > 0)
        {
            StateOf(hitActor).LastHitMs = NowMs;
        }

        string monster = hitActor.Member is null ? placement.Members.First(entry => entry.Id == hitActor.Id).Monster.QualifiedId : "";
        _context.Raise(TacticsHooks.MemberDamaged, new MemberDamagedRaised(Area.QualifiedId, struck.Id, hitActor.Id, hitActor.Member is not null, monster, by?.Body.Id ?? "", by?.Id ?? "", damageDealt, NowMs));

        if (placement.Pain is BodyPainRule pain && pain.Chance > 0)
        {
            int threshold = (int)Math.Round(pain.Chance * 10000.0, MidpointRounding.AwayFromZero);
            long roll = _context.Dice.Roll(1, 10000);
            if (roll <= threshold)
            {
                if (pain.Interrupt && struck.Actors.TryGetValue(hitActor.Id, out ActorState? actorState) && actorState.Action is RunningAction running)
                {
                    TimedAction runningDef = ActionNamed(running.Action);
                    string phaseName = running.Phase >= 0 && running.Phase < TacticsActionTypes.Phases.Count ? TacticsActionTypes.Phases[running.Phase] : "";
                    bool canInterrupt = pain.ForceInterrupt || runningDef.Interruptible.Any(p => string.Equals(p, phaseName, StringComparison.Ordinal));
                    if (canInterrupt)
                    {
                        CutShort(hitActor, actorState, runningDef, "pain", by?.Body.Id);
                    }
                }

                if (pain.Condition is Definition painCond)
                {
                    DurableCombatantState durable = hitActor.Member?.Durable ?? hitActor.Fighter!.State;
                    long? painEmitIv = Systemic.SystemicDefinitions.EmitIntervalMsOf(painCond);
                    bool hasPainEmit = painEmitIv is long piv && piv > 0 && Systemic.SystemicDefinitions.EmitsOf(painCond).Count > 0;
                    long? painDefaultDur = Systemic.SystemicDefinitions.DefaultDurationMsOf(painCond);
                    bool isSystemicPain = hasPainEmit
                        || Systemic.SystemicDefinitions.OnExpireOf(painCond) is not null
                        || painDefaultDur is not null;
                    long systemicNow = Math.Max(Campaign.Time.GameMs, Campaign.Clock.ElapsedMs);
                    Conditions.ConditionExpiry? painExpiry = pain.DurationMs is int durMs && durMs > 0
                        ? (isSystemicPain
                            ? Conditions.ConditionExpiry.SystemicGameMs(checked(systemicNow + durMs))
                            : Conditions.ConditionExpiry.GameMs(checked(NowMs + durMs)))
                        : (isSystemicPain && painDefaultDur is long defDur
                            ? Conditions.ConditionExpiry.SystemicGameMs(checked(systemicNow + defDur))
                            : null);
                    long? painNextEmit = hasPainEmit ? checked(systemicNow + painEmitIv!.Value) : null;
                    durable.ActiveConditions.Apply(painCond, painExpiry, nextEmitGameMs: painNextEmit, replaceExpiry: painExpiry is not null);
                    if (isSystemicPain)
                    {
                        if (hitActor.Member is Characters.Character painChar)
                        {
                            Systemic.SystemicDomain.SyncPartyMemberClockIndex(Campaign, painChar);
                        }
                        else if (hitActor.Fighter is BodyMember painFighter)
                        {
                            Systemic.SystemicDomain.SyncBodyMemberClockIndex(Campaign, painFighter);
                        }
                    }
                }
            }
        }

        if (placement.OnDamaged is Definition onDamaged && !Over && _bodies.ContainsKey(struck.Id))
        {
            string? before = _state.Struck;
            _state.Struck = struck.Id;
            try
            {
                _context.RunChain(onDamaged);
            }
            finally
            {
                _state.Struck = before;
            }
        }
    }

    /// <summary>
    /// <paramref name="actor"/>, a member, is down, struck by <paramref name="by"/> (null when no
    /// body struck): what it was doing is cut short, and tactics.member_down is raised. If it was
    /// the last of its body standing, a monster body is defeated, and the party is defeated (the
    /// campaign's wipe policy, else the game ends).
    /// </summary>
    private void Fall(Actor actor, Actor? by)
    {
        TacticalBody body = actor.Body;
        BodyPlacement placement = PlacementOf(body);
        if (body.Actors.TryGetValue(actor.Id, out ActorState? state) && state.Action is RunningAction running)
        {
            CutShort(actor, state, ActionNamed(running.Action), "down", null);
        }

        _context.Emit(new MemberDownFact(Area.QualifiedId, body.Id, placement.Name, actor.Id, actor.Name, NowMs));
        string monster = actor.Member is null ? placement.Members.First(entry => entry.Id == actor.Id).Monster.QualifiedId : "";
        _context.Raise(TacticsHooks.MemberDown, new MemberDownRaised(Area.QualifiedId, body.Id, actor.Id, actor.Member is not null, monster, by?.Body.Id ?? "", by?.Id ?? "", NowMs));
        bool isCompanion = placement.CompanionPartyIndex.HasValue;
        bool vitalDown = (placement.Party || isCompanion)
            && actor.Member is Character fallen
            && PartyFormation.PositionOf(_context.Runner, fallen)?.Vital == true;
        if (isCompanion)
        {
            // Downed companions remain in the world on their downed frame for revival; only wipe if the whole party is down.
            if ((vitalDown || Campaign.Party.All(m => DefeatedRule.Holds(_context.Rules, m))) && !Campaign.Ended)
            {
                _context.DefeatParty();
            }

            return;
        }

        if ((vitalDown || ActorsOf(body).All(Down)) && _bodies.ContainsKey(body.Id) && !Campaign.Ended)
        {
            if (placement.Party)
            {
                if (!vitalDown && CompanionsActive)
                {
                    int nextStanding = -1;
                    for (int i = 0; i < Campaign.Party.Count; i++)
                    {
                        if (!DefeatedRule.Holds(_context.Rules, Campaign.Party[i]))
                        {
                            nextStanding = i;
                            break;
                        }
                    }

                    if (nextStanding >= 0)
                    {
                        SwapLeader(nextStanding);
                        return;
                    }
                }

                _context.DefeatParty();
            }
            else
            {
                Defeat(body);
            }
        }
    }

    /// <summary>
    /// Applies floored systemic stimulus track damage directly to one living non-party tactical
    /// member through Tactics' own state, facts, pain/damaged reactions, member-down, and defeat pipeline.
    /// Safe for both the active area and already-persisted offscreen areas.
    /// </summary>
    internal bool ApplyStimulusTrackDamage(string bodyId, string memberId, Definition track, decimal flooredAmount, string stimulusId)
    {
        if (flooredAmount <= 0m || !_bodies.TryGetValue(bodyId, out TacticalBody? body))
        {
            return false;
        }

        BodyPlacement placement = PlacementOf(body);
        if (placement.Party || !body.Members.TryGetValue(memberId, out BodyMember? fighter))
        {
            return false;
        }

        MemberPlacement? named = placement.Members.FirstOrDefault(entry => string.Equals(entry.Id, memberId, StringComparison.Ordinal));
        if (named is null)
        {
            return false;
        }

        if (fighter.Defeated)
        {
            return false;
        }

        Evaluator evaluator = new(_context.Rules, _context.Dice);
        Creature creature = Combatant.FromMonsterState(_context.Rules, (Definition)named.Monster, fighter.Name, fighter.State).Creature;
        TrackOperations.Damage(evaluator, creature, track, flooredAmount);
        decimal remaining = creature.Track(track.Id).Current ?? 0m;
        _context.Emit(new SceneDamageFact(0, fighter.Name, track, flooredAmount, remaining, stimulusId));

        Actor hitActor = new(body, memberId, fighter.Name, null, fighter);
        Definition? combat = Combat.DefeatedRule.DefaultCombat(_context.Rules);
        bool fell = combat is not null
            ? CampaignRunner.Located(combat, "$.defeated", () => evaluator.Evaluate(_context.Rules.Expression(combat, "$.defeated"), creature, null).Boolean)
            : remaining <= 0m;
        if (fell)
        {
            fighter.Defeated = true;
            Fall(hitActor, null);
        }
        else if (!Campaign.Ended && _bodies.ContainsKey(body.Id))
        {
            HandleMemberDamaged(body, placement, hitActor, null, flooredAmount);
        }

        return true;
    }

    /// <summary>
    /// Applies floored systemic stimulus track damage directly to one living party member
    /// through Tactics' own state, facts, pain/damaged reactions, member-down, and party-defeat pipeline.
    /// </summary>
    internal bool ApplyPartyStimulusTrackDamage(Character member, Definition track, decimal flooredAmount, string stimulusId)
    {
        if (flooredAmount <= 0m || Over || DefeatedRule.Holds(_context.Rules, member))
        {
            return false;
        }

        Actor? hitActor = null;
        foreach (TacticalBody body in _bodies.Values)
        {
            foreach (Actor candidate in ActorsOf(body))
            {
                if (ReferenceEquals(candidate.Member, member))
                {
                    hitActor = candidate;
                    break;
                }
            }

            if (hitActor is not null)
            {
                break;
            }
        }

        if (hitActor is null)
        {
            return false;
        }

        Evaluator evaluator = new(_context.Rules, _context.Dice);
        Creature creature = member.ToLiveCreature(member.Name);
        TrackOperations.Damage(evaluator, creature, track, flooredAmount);
        SceneOperations.Sync(member, creature);
        decimal remaining = creature.Track(track.Id).Current ?? 0m;
        int memberNumber = Campaign.Party.IndexOf(member) + 1;
        _context.Emit(new SceneDamageFact(memberNumber, member.Name, track, flooredAmount, remaining, stimulusId));

        bool fell = DefeatedRule.Holds(_context.Rules, member);
        if (fell)
        {
            Fall(hitActor, null);
        }
        else if (!Over && _bodies.ContainsKey(hitActor.Body.Id))
        {
            HandleMemberDamaged(hitActor.Body, PlacementOf(hitActor.Body), hitActor, null, flooredAmount);
        }

        return true;
    }

    /// <summary>
    /// Every member of <paramref name="body"/> is down: it leaves the area for good (its
    /// motion, actions and what it remembered go with it, and it is never placed again), the
    /// party is paid its members' monsters' xp and loot, then its placement's on_defeat event runs,
    /// and last tactics.body_defeated is raised.
    /// </summary>
    private void Defeat(TacticalBody body)
    {
        BodyPlacement placement = PlacementOf(body);
        _bodies.Remove(body.Id);
        if (!_state.Defeated.TryGetValue(Area.QualifiedId, out SortedSet<string>? defeated))
        {
            defeated = new SortedSet<string>(StringComparer.Ordinal);
            _state.Defeated[Area.QualifiedId] = defeated;
        }

        bool partyInArea = IsPartyArea;
        defeated.Add(body.Id);
        _context.Emit(new BodyDefeatedFact(Area.QualifiedId, body.Id, placement.Name, body.X, body.Y, NowMs));
        if (partyInArea && placement.ActorId is string defeatedActor)
        {
            _context.Emit(new FaultFact("kill", Area.QualifiedId, body.X, body.Y, $"actor:{defeatedActor}", defeatedActor, []));
        }
        if (!TryDropCorpse(body, placement))
        {
            List<Definition> monsters = placement.Members.Select(member => (Definition)member.Monster).ToList();
            if (IsContinuous && placement.DropPickups && WorldInteractionDomain.Find(Campaign.Domains) is WorldInteractionState wiState)
            {
                if (partyInArea)
                {
                    _context.Runner.PayTacticalXp(monsters, _context.Dice, _context.FactSink);
                }

                (Dictionary<string, decimal> coins, List<string> items) = _context.Runner.RollTacticalCorpseLoot(monsters, _context.Dice);
                if (partyInArea && coins.Count > 0)
                {
                    _context.Runner.DeliverCorpseLoot(coins, [], _context.FactSink);
                }

                SpatialVec3 dropPos = WorldPosOf(body);
                int dropIdx = 0;
                foreach (string itemId in items)
                {
                    if (_context.Rules.Find(DefinitionTypes.Item, itemId, out _) is not Definition itemDef)
                    {
                        continue;
                    }

                    ItemCopy rolledCopy = ItemCopy.Default(itemDef);
                    wiState.DroppedPickups.Add(new DroppedPickup(
                        $"drop_{body.Id}_{NowMs}_{dropIdx++}",
                        Area.QualifiedId,
                        dropPos.X,
                        dropPos.Y,
                        dropPos.Z,
                        rolledCopy));
                }

                Campaign.Domains.Find(Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
            }
            else if (partyInArea)
            {
                _context.PaySpoils(monsters);
            }
        }
        if (partyInArea && placement.OnDefeat is IDefinition onDefeat)
        {
            SpatialVec3? prevPos = _state.LastDefeatedPos;
            string? prevId = _state.LastDefeatedBodyId;
            WorldPoint center = CenterPointOf(body);
            _state.LastDefeatedPos = new SpatialVec3(center.X, center.Y, center.Z);
            _state.LastDefeatedBodyId = body.Id;
            try
            {
                _context.RunChain((Definition)onDefeat);
            }
            finally
            {
                _state.LastDefeatedPos = prevPos;
                _state.LastDefeatedBodyId = prevId;
            }
        }

        SpatialVec3 defeatedPos = WorldPosOf(body);
        _context.Raise(TacticsHooks.BodyDefeated, new BodyDefeatedRaised(
            Area.QualifiedId,
            body.Id,
            placement.Faction,
            placement.Members.Select(member => member.Monster.QualifiedId).ToList(),
            NowMs,
            defeatedPos.X,
            defeatedPos.Y,
            defeatedPos.Z,
            body.X,
            body.Y));
    }

    /// <summary>The <c>members</c> command: each body's members, their tracks and whether they are down.</summary>
    public MembersFact Members()
    {
        List<MembersFact.Entry> entries = [];
        foreach (TacticalBody body in _bodies.Values)
        {
            BodyPlacement placement = PlacementOf(body);
            foreach (Actor actor in ActorsOf(body).Where(actor => actor.Member is not null || actor.Fighter is not null))
            {
                DurableCombatantState state = actor.Member?.Durable ?? actor.Fighter!.State;
                List<MembersFact.Track> tracks = state.Tracks
                    .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .Select(entry => new MembersFact.Track(entry.Key, entry.Value.Current, entry.Value.Max))
                    .ToList();
                entries.Add(new MembersFact.Entry(body.Id, placement.Name, actor.Id, actor.Name, tracks, state.Conditions.Select(condition => condition.Name).ToList(), Down(actor), body.Places.GetValueOrDefault(actor.Id)));
            }
        }

        List<string> defeated = _state.Defeated.TryGetValue(Area.QualifiedId, out SortedSet<string>? gone) ? gone.ToList() : [];
        return new MembersFact(Area.QualifiedId, NowMs, entries, defeated);
    }
}
