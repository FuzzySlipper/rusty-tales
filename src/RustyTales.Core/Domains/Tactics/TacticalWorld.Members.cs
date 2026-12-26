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
/// body's members are the party; another body's are the characters made for the members its
/// placement names. A body with no members acts as itself.
/// </summary>
internal sealed partial class TacticalWorld
{
    /// <summary>Whether <paramref name="id"/> was defeated in this area: it is never placed again.</summary>
    private bool Defeated(string id) => _state.Defeated.TryGetValue(Area.QualifiedId, out SortedSet<string>? defeated) && defeated.Contains(id);

    /// <summary>
    /// Gives each placed body's members that have no character yet (just placed, or newly named
    /// by its placement) one. Someone written in the area's tactics is made once and stays the
    /// same character; the members of a spawned body are made with it. With a formation, a member
    /// without a position takes the first free one in its fill order.
    /// </summary>
    private void Muster()
    {
        foreach (TacticalBody body in _bodies.Values)
        {
            BodyPlacement placement = PlacementOf(body);
            foreach (MemberPlacement member in placement.Members.Where(member => MemberOf(body, member) is null && !Vacated(placement, member)))
            {
                body.Members[member.Id] = Enlist(body, member).Id;
            }

            if (placement.Formation is IDefinition formation)
            {
                List<string> free = FormationShape.Read(_context.Definitions, formation).Fill.Where(position => !body.Places.ContainsValue(position)).ToList();
                foreach (string member in placement.Members.Select(member => MemberOf(body, member)?.Id).OfType<string>().Where(member => !body.Places.ContainsKey(member)).Take(free.Count).ToList())
                {
                    body.Places[member] = free[0];
                    free.RemoveAt(0);
                }
            }
        }
    }

    private bool Vacated(BodyPlacement placement, MemberPlacement member) => _state.IsVacated(Area.QualifiedId, placement.Id, member.Id);

    /// <summary>Whether everyone <paramref name="placement"/> is for has gone their own way, so there is nobody to place.</summary>
    private bool Abandoned(BodyPlacement placement) => placement.Members.Count > 0 && placement.Members.All(member => Vacated(placement, member));

    /// <summary>The character who is <paramref name="body"/>'s member <paramref name="member"/>, or null before there is one.</summary>
    private Character? MemberOf(TacticalBody body, MemberPlacement member) =>
        body.Members.TryGetValue(member.Id, out string? id) ? Characters.Find(id) : null;

    private CharacterCollection Characters => Campaign.Characters.AllCharacters;

    /// <summary>The character for a member that has none yet: the one its place in the area's tactics already made, else a new one.</summary>
    private Character Enlist(TacticalBody body, MemberPlacement member)
    {
        Character made = CharacterMaker.Start(_context.Rules, (Definition)member.Template!, member.Name);
        if (Setup.Placement(body.Id) is null)
        {
            Characters.AddNumbered(made);
        }
        else
        {
            CharacterSource source = TacticsMembers.SourceOf(Setup.Area, body.Id, member.Id);
            if (Characters.Ids.Conflict(source) is null && Characters.Find(source.Id) is Character known)
            {
                return known;
            }

            if (!Characters.AddWritten(made, source, out string problem))
            {
                throw new InvalidOperationException(problem);
            }
        }

        CharacterMaker.Finish(_context.Rules, made, Campaign);
        return made;
    }

    /// <summary>The area respawns: everyone written here is as they started, though still who they were.</summary>
    private void RenewMembers()
    {
        foreach (BodyPlacement placement in Setup.Placements)
        {
            foreach (MemberPlacement member in placement.Members.Where(member => !Vacated(placement, member)))
            {
                if (Characters.Find(TacticsMembers.SourceOf(Setup.Area, placement.Id, member.Id).Id) is not Character known || Campaign.Party.Contains(known))
                {
                    continue;
                }

                Character start = CharacterMaker.Start(_context.Rules, (Definition)member.Template!, member.Name);
                start.Id = known.Id;
                CharacterMaker.Finish(_context.Rules, start, Campaign);
                start.Durable.CopyInto(known.Durable);
                known.Equipment.Replace(start.Equipment.Copies);
                known.Pack.Replace(start.Pack);
                known.Balances.Clear();
                foreach ((string coin, decimal amount) in start.Balances)
                {
                    known.Balances[coin] = amount;
                }

                known.ActsAs = start.ActsAs;
            }
        }

        Systemic.SystemicDomain.MarkClockIndexDirty(Campaign);
    }

    /// <summary>Takes the members of a spawned body that is gone out of the campaign; those written in the area's tactics stay, and so does anyone the campaign keeps, on no map.</summary>
    private void Disband(TacticalBody body)
    {
        if (body.IsPerson)
        {
            foreach (Character who in body.Members.Values.Select(Characters.Find).OfType<Character>().Where(who => !Campaign.Party.Contains(who)).ToList())
            {
                Depart(who);
            }

            return;
        }

        if (Setup.Placement(body.Id) is not null)
        {
            return;
        }

        foreach (Character member in body.Members.Values.Select(Characters.Find).OfType<Character>().Where(member => !Campaign.Party.Contains(member)).ToList())
        {
            _context.Runner.Temporaries.BodyGone(_context, member);
        }
    }

    /// <summary>The creature <paramref name="actor"/>'s expressions read as self, over its own state, or none for a body acting as itself.</summary>
    internal static Creature? SelfOf(Actor actor) => actor.Member?.ToLiveCreature(actor.Name);

    /// <summary>Whether <paramref name="actor"/> is one of the player's party.</summary>
    private bool InParty(Actor actor) => actor.Member is Character member && Campaign.Party.Contains(member);

    /// <summary>The definition a member that isn't in the party was made from, for the hooks; empty for a party member.</summary>
    private string MadeFrom(Actor actor) => InParty(actor) ? "" : actor.Member?.Template?.QualifiedId ?? "";

    /// <summary>The creature the actor <paramref name="creature"/> names reads as self, or null when none here has one.</summary>
    internal Creature? SelfOf(string creature) => ActorById(creature) is Actor actor ? SelfOf(actor) : null;

    /// <summary>
    /// Runs <paramref name="operations"/>' operations at <paramref name="path"/> on the member <paramref name="creature"/>
    /// names by ID, for a native domain or a script (<see cref="DomainContext.RunOperations"/>).
    /// One they leave down falls, as a hit's would. Someone lying defeated here can be named too, to revive them or
    /// change what they carry. Returns why they can't run, or null when they ran.
    /// </summary>
    public string? Operate(string creature, Definition operations, string path = "$.operations")
    {
        if (_state.Lying(Campaign).FirstOrDefault(lying => lying.Who.Id == creature && lying.Body.Area == Area.QualifiedId).Who is Character fallen)
        {
            _context.RunOperations(operations, path, fallen, null);
            return null;
        }

        if (ActorById(creature) is not Actor actor)
        {
            return NoActor(creature);
        }

        if (actor.Member is not Character member)
        {
            return $"{actor.Name} acts as a body, with no member to run operations on.";
        }

        if (_context.RunOperations(operations, path, member, null))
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
    /// member, in the order the body lists them. A member the hit leaves down falls,
    /// and when the last falls the body is defeated.
    /// </summary>
    private void Hit(TacticalBody struck, Definition source, Actor? by, long? projectile, BoardPoint from) =>
        HitActor(struck, StruckMember(struck, from), source, by, projectile);

    /// <summary>Strikes one member of <paramref name="struck"/> (none, for a body with no members to hurt), then runs <c>on_hit</c>.</summary>
    private void HitActor(TacticalBody struck, Actor? hitActor, Definition source, Actor? by, long? projectile) =>
        HitMembers(struck, [hitActor], source, by, projectile);

    /// <summary>Strikes every standing member of <paramref name="struck"/> (a blast, a splash), then runs <c>on_hit</c> once for the body.</summary>
    private void HitArea(TacticalBody struck, Definition source, Actor? by)
    {
        List<Actor?> standing = [.. ActorsOf(struck).Where(actor => actor.Member is not null && !Down(actor))];
        HitMembers(struck, standing.Count > 0 ? standing : [null], source, by, projectile: null);
    }

    private void HitMembers(TacticalBody struck, List<Actor?> members, Definition source, Actor? by, long? projectile)
    {
        if (IsAwayFighting(struck))
        {
            return;
        }

        BodyPlacement placement = PlacementOf(struck);
        for (int index = 0; index < members.Count; index++)
        {
            if (index > 0 && (Over || !_bodies.ContainsKey(struck.Id)))
            {
                break;
            }

            Actor? hitActor = members[index];
            string? memberName = hitActor?.Member is not null && (placement.Members.Count != 1) ? hitActor.Name : null;
            string? memberId = hitActor?.Member?.Id;
            _context.Emit(new BodyHitFact(Area.QualifiedId, struck.Id, placement.Name, memberName, by?.Body.Id, by?.Id, by?.Name, source.QualifiedId, projectile, struck.X, struck.Y, NowMs, memberId));
            if (struck.IsPerson && by is not null && memberId is not null)
            {
                _context.Emit(FaultAt("attack", struck, by.Id, memberId));
            }

            if (index == 0)
            {
                ProvokeAround(struck, by);
            }

            if (hitActor is not null)
            {
                HurtMember(struck, placement, hitActor, source, by);
            }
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

    /// <summary>Runs <paramref name="source"/>'s combat action or hit operations on one member, who may fall or react to the pain.</summary>
    private void HurtMember(TacticalBody struck, BodyPlacement placement, Actor hitActor, Definition source, Actor? by)
    {
        bool fell = false;
        decimal damageDealt = 0m;
        if (source.Json.TryGetProperty("combat_action", out _))
        {
            (fell, damageDealt) = ResolveCombatActionHit(hitActor, source, by);
        }
        else if (source.Json.TryGetProperty("hit", out _))
        {
            decimal hpBefore = CurrentPrimaryTrack(hitActor);
            fell = hitActor.Member is Character member && _context.RunOperations(source, "$.hit", member, null);

            damageDealt = Math.Max(0m, hpBefore - CurrentPrimaryTrack(hitActor));
        }

        if (fell)
        {
            Fall(hitActor, by);
        }
        else if (damageDealt > 0 && !Over && _bodies.ContainsKey(struck.Id))
        {
            HandleMemberDamaged(struck, placement, hitActor, by, damageDealt);
        }
    }

    private (bool Down, decimal DamageDealt) ResolveCombatActionHit(Actor hitActor, Definition source, Actor? by)
    {
        if (hitActor.Member is not Character defender)
        {
            return (false, 0m);
        }

        // A body acting as itself strikes as its first standing member. When no one strikes (a trap's
        // projectile), the attacker's expressions read the defender.
        Character attacker = by?.Member
            ?? (by is null ? null : ActorsOf(by.Body).FirstOrDefault(actor => actor.Member is not null && !Down(actor))?.Member)
            ?? defender;
        Definition combatAction = (Definition)_context.Definitions.Reference(source, "$.combat_action");
        return _context.RunCombatAction(combatAction, attacker, ResolveWeaponCopy(by, source), defender);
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

        SpatialVec3 struckPos = WorldPosOf(struck);
        _context.Raise(TacticsHooks.MemberDamaged, new MemberDamagedRaised(Area.QualifiedId, struck.Id, hitActor.Id, InParty(hitActor), MadeFrom(hitActor), by?.Body.Id ?? "", by?.Id ?? "", damageDealt, NowMs, struckPos.X, struckPos.Y, struckPos.Z));

        if (placement.Pain is BodyPainRule pain && pain.Chance > 0)
        {
            int threshold = (int)Math.Round(pain.Chance * 10000.0, MidpointRounding.AwayFromZero);
            long roll = _context.Dice.Roll(1, 10000);
            if (roll <= threshold)
            {
                if (pain.Interrupt && !LandsFirst(hitActor, CutByPain))
                {
                    CutByPain();
                }

                void CutByPain()
                {
                    if (!struck.Actors.TryGetValue(hitActor.Id, out ActorState? actorState) || actorState.Action is not RunningAction running)
                    {
                        return;
                    }

                    TimedAction runningDef = ActionNamed(running.Action);
                    string phaseName = running.Phase >= 0 && running.Phase < TacticsActionTypes.Phases.Count ? TacticsActionTypes.Phases[running.Phase] : "";
                    bool canInterrupt = pain.ForceInterrupt || runningDef.Interruptible.Any(p => string.Equals(p, phaseName, StringComparison.Ordinal));
                    if (canInterrupt)
                    {
                        CutShort(hitActor, actorState, runningDef, "pain", by?.Body.Id);
                    }
                }

                if (pain.Condition is Definition painCond && hitActor.Member is Character pained)
                {
                    long? painEmitIv = Systemic.SystemicDefinitions.EmitIntervalMsOf(painCond);
                    bool hasPainEmit = painEmitIv is long piv && piv > 0 && Systemic.SystemicDefinitions.EmitsOf(painCond).Count > 0;
                    long? painDefaultDur = Systemic.SystemicDefinitions.DefaultDurationMsOf(painCond);
                    bool isSystemicPain = hasPainEmit
                        || Systemic.SystemicDefinitions.OnExpireOf(painCond) is not null
                        || painDefaultDur is not null;
                    long systemicNow = Campaign.Time.GameMs;
                    Conditions.ConditionExpiry? painExpiry = pain.DurationMs is int durMs && durMs > 0
                        ? (isSystemicPain
                            ? Conditions.ConditionExpiry.SystemicGameMs(checked(systemicNow + durMs))
                            : Conditions.ConditionExpiry.GameMs(checked(NowMs + durMs)))
                        : (isSystemicPain && painDefaultDur is long defDur
                            ? Conditions.ConditionExpiry.SystemicGameMs(checked(systemicNow + defDur))
                            : null);
                    long? painNextEmit = hasPainEmit ? checked(systemicNow + painEmitIv!.Value) : null;
                    pained.ActiveConditions.Apply(painCond, painExpiry, nextEmitGameMs: painNextEmit, replaceExpiry: painExpiry is not null);
                    if (isSystemicPain)
                    {
                        Systemic.SystemicDomain.SyncClockIndex(Campaign, pained);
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
    /// the last of its body standing, the body is defeated; for the party's body that is the party's
    /// defeat (the campaign's wipe policy, else the game ends).
    /// </summary>
    private void Fall(Actor actor, Actor? by)
    {
        if (_state.Moment is RoundMoment moment)
        {
            if (!moment.IsFalling(actor.Id))
            {
                moment.Falls.Add((actor, by));
            }

            return;
        }

        TacticalBody body = actor.Body;
        BodyPlacement placement = PlacementOf(body);
        if (body.Actors.TryGetValue(actor.Id, out ActorState? state) && state.Action is RunningAction running)
        {
            CutShort(actor, state, ActionNamed(running.Action), "down", null);
        }

        SpatialVec3 bodyPos = WorldPosOf(body);
        _context.Emit(new MemberDownFact(Area.QualifiedId, body.Id, placement.Name, actor.Id, actor.Name, NowMs));
        _context.Raise(TacticsHooks.MemberDown, new MemberDownRaised(Area.QualifiedId, body.Id, actor.Id, InParty(actor), MadeFrom(actor), by?.Body.Id ?? "", by?.Id ?? "", NowMs, bodyPos.X, bodyPos.Y, bodyPos.Z));
        if (body.IsPerson)
        {
            _context.Emit(FaultAt("kill", body, by?.Id, actor.Id));
        }

        bool isCompanion = placement.CompanionId is not null;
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
                Defeat(body, by);
            }
        }
    }

    /// <summary>
    /// Applies floored systemic stimulus track damage to one member still standing, through the same facts,
    /// pain reactions, member-down and defeat as a hit's. Works in the area the party is in and in one it has left.
    /// </summary>
    internal bool ApplyStimulusTrackDamage(Character member, Definition track, decimal flooredAmount, string stimulusId)
    {
        if (flooredAmount <= 0m
            || (Over && Campaign.Party.Contains(member))
            || DefeatedRule.Holds(_context.Rules, member)
            || _bodies.Values.SelectMany(ActorsOf).FirstOrDefault(actor => actor.Member == member) is not Actor hitActor)
        {
            return false;
        }

        Evaluator evaluator = new(_context.Rules, _context.Dice);
        Creature creature = member.ToLiveCreature(member.Name);
        TrackOperations.Damage(evaluator, creature, track, flooredAmount);
        decimal remaining = creature.Track(track.Id).Current ?? 0m;
        _context.Emit(new SceneDamageFact(Campaign.Party.IndexOf(member) + 1, member.Name, track, flooredAmount, remaining, stimulusId));
        _context.Runner.NoteFalls([member], _context.Dice, _context.FactSink);
        if (DefeatedRule.Holds(_context.Rules, member))
        {
            Fall(hitActor, null);
        }
        else if (!Campaign.Ended && _bodies.ContainsKey(hitActor.Body.Id))
        {
            HandleMemberDamaged(hitActor.Body, PlacementOf(hitActor.Body), hitActor, null, flooredAmount);
        }

        return true;
    }

    /// <summary>An attack on someone, or their death, with whoever saw it happen.</summary>
    private FaultFact FaultAt(string fault, TacticalBody body, string? by, string subject)
    {
        WorldPoint place = body.HasWorldPose
            ? new WorldPoint(Area.QualifiedId, body.WorldX!.Value, body.WorldY!.Value, body.WorldZ!.Value)
            : new WorldPoint(Area.QualifiedId, body.X, body.Y);
        List<string> witnesses = _context.Runner.Actors.WitnessesOf(by, (Definition)Area, place, Witnesses.DefaultAwareness);
        return new FaultFact(fault, Area.QualifiedId, body.X, body.Y, $"character:{subject}", by, subject, witnesses);
    }

    /// <summary>
    /// Every member of <paramref name="body"/> is down: it leaves the area for good (its
    /// motion, actions and what it remembered go with it, and it is never placed again), the
    /// party is paid its members' xp and loot, then its placement's on_defeat event runs,
    /// tactics.body_defeated is raised, and last a spawned body's members leave the campaign,
    /// unless it can be searched: then it lies there with them (<see cref="Lay"/>).
    /// </summary>
    private void Defeat(TacticalBody body, Actor? by)
    {
        BodyPlacement placement = PlacementOf(body);
        SpatialVec3 defeatedPos = WorldPosOf(body);
        WorldPoint center = CenterPointOf(body);
        _bodies.Remove(body.Id);
        bool partyInArea = IsPartyArea;
        if (!body.IsPerson)
        {
            if (!_state.Defeated.TryGetValue(Area.QualifiedId, out SortedSet<string>? defeated))
            {
                defeated = new SortedSet<string>(StringComparer.Ordinal);
                _state.Defeated[Area.QualifiedId] = defeated;
            }

            defeated.Add(body.Id);
        }

        _context.Emit(new BodyDefeatedFact(Area.QualifiedId, body.Id, placement.Name, body.X, body.Y, NowMs));
        int ttlMs = placement.CorpseTtlMs ?? Setup.CorpseTtlMs;
        PayFor(body, placement, by, searchable: ttlMs > 0);
        if (ttlMs > 0)
        {
            Lay(body, placement, ttlMs);
        }

        if (partyInArea && placement.OnDefeat is IDefinition onDefeat)
        {
            SpatialVec3? prevPos = _state.LastDefeatedPos;
            string? prevId = _state.LastDefeatedBodyId;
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

        _context.Raise(TacticsHooks.BodyDefeated, new BodyDefeatedRaised(
            Area.QualifiedId,
            body.Id,
            placement.Faction,
            placement.Members.Select(member => member.Template?.QualifiedId).OfType<string>().ToList(),
            NowMs,
            defeatedPos.X,
            defeatedPos.Y,
            defeatedPos.Z,
            body.X,
            body.Y));
        if (ttlMs <= 0)
        {
            Disband(body);
        }
    }

    /// <summary>The <c>members</c> command: each body's members, their tracks and whether they are down.</summary>
    public MembersFact Members()
    {
        List<MembersFact.Entry> entries = [];
        foreach (TacticalBody body in _bodies.Values)
        {
            BodyPlacement placement = PlacementOf(body);
            foreach (Actor actor in ActorsOf(body))
            {
                if (actor.Member?.Durable is not DurableCombatantState state)
                {
                    continue;
                }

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
