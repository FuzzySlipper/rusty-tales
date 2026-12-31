using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// The bodies of the current tactical area at one moment of game time
/// (<see cref="NowMs"/>): placing them, starting and committing their motions,
/// and resolving who gets a contested cell. A body in motion still stands
/// where it started (its source cell is authoritative) and holds the slots it
/// will take in the next cell, so no other body can step in; nothing about it
/// changes until the motion commits at its end time.
/// </summary>
internal sealed partial class TacticalWorld
{
    private readonly CampaignContext _context;

    private readonly TacticsState _state;

    private readonly SlotLayout _layout;

    private readonly SortedDictionary<string, TacticalBody> _bodies;

    private readonly bool _readOnly;

    private readonly long _readOnlyNowMs;

    /// <summary>What a read-only view has already found out: nothing moves or falls while it is read, so each is asked once.</summary>
    private readonly Dictionary<(TacticalBody From, TacticalBody To), (bool Seen, string? BlockedBy)> _sights = [];

    private readonly Dictionary<Character, bool> _down = [];

    private TacticalWorld(CampaignContext context, TacticsArea setup, long nowMs, bool readOnly = false, bool skipSetup = false)
    {
        _context = context;
        _state = TacticsDomain.StateOf(context.State);
        _readOnly = readOnly;
        _readOnlyNowMs = nowMs;
        Setup = setup;
        _layout = SlotLayout.For(context.Definitions, setup.Area, context.Campaign.Campaign);
        string areaId = setup.Area.QualifiedId;
        if (readOnly || skipSetup)
        {
            _bodies = _state.Areas.TryGetValue(areaId, out SortedDictionary<string, TacticalBody>? existing)
                ? existing
                : new SortedDictionary<string, TacticalBody>(StringComparer.Ordinal);
            if (!readOnly)
            {
                _state.NowMs = nowMs;
                _state.NowSetAtMs = context.Campaign.Clock.PresentMs;
            }

            return;
        }

        _state.NowMs = nowMs;
        _state.NowSetAtMs = context.Campaign.Clock.PresentMs;
        if (!_state.Areas.TryGetValue(areaId, out SortedDictionary<string, TacticalBody>? bodies))
        {
            bodies = new SortedDictionary<string, TacticalBody>(StringComparer.Ordinal);
            _state.Areas[areaId] = bodies;
        }

        _bodies = bodies;
        Place();
        SyncParty();
        SyncPeople();
        Muster();
    }

    public TacticsArea Setup { get; }

    public long NowMs => _readOnly ? _readOnlyNowMs : _state.NowMs;

    private CampaignState Campaign => _context.Campaign;

    private Definition Area => (Definition)Setup.Area;

    private bool PartyHere => Campaign.Area == Area && Campaign.Party.Count > 0;

    /// <summary>Whether the party is currently in this tactical area (even in party-free campaigns).</summary>
    private bool IsPartyArea => Campaign.Area == Area;

    /// <summary>
    /// Whether this moment's world is done with: the game ended, or the party fell or left mid-step. What lands at the
    /// moment the party falls in a round of simultaneous turns still does.
    /// </summary>
    private bool Over => Campaign.Ended || !PartyHere || (_state.Pacing.PartyFell && _state.Moment is null);

    /// <summary>Whether active tactical simulation must stop (campaign ended, left this area, or awaiting blocking input), supporting empty-party campaigns (#12016).</summary>
    private bool SimulationHalted => Campaign.Ended || !IsPartyArea || _context.Runner.IsWorldHeld() || _context.Runner.SettingOut;

    /// <summary>Whether <paramref name="body"/> is the party's while it is in a turn-based fight: no one on the map can fight it until that ends.</summary>
    private bool IsAwayFighting(TacticalBody body) => Campaign.PendingCombat is not null && PlacementOf(body).Party;

    /// <summary>The bodies of the party's area at <paramref name="nowMs"/>, placed and with the party body where the party is; null when the area has no tactics.</summary>
    public static TacticalWorld? Open(CampaignContext context, long nowMs) =>
        TacticsArea.Find(context.Definitions, context.Campaign.Area.QualifiedId) is TacticsArea setup ? new TacticalWorld(context, setup, nowMs) : null;

    /// <summary>
    /// Opens an explicit tactical area <paramref name="areaId"/> at <paramref name="nowMs"/>.
    /// For the active area, behaves like <see cref="Open"/>; for an offscreen area, uses only
    /// already-persisted bodies in <see cref="TacticsState.Areas"/> without spawning unvisited areas
    /// or touching the party body, returning <see langword="null"/> if never visited.
    /// </summary>
    public static TacticalWorld? OpenForArea(CampaignContext context, string areaId, long nowMs)
    {
        if (TacticsArea.Find(context.Definitions, areaId) is not TacticsArea setup)
        {
            return null;
        }

        if (string.Equals(context.Campaign.Area.QualifiedId, areaId, StringComparison.Ordinal))
        {
            return new TacticalWorld(context, setup, nowMs);
        }

        TacticsState? tactics = TacticsDomain.Find(context.State);
        if (tactics is null || !tactics.Areas.ContainsKey(areaId))
        {
            return null;
        }

        return new TacticalWorld(context, setup, nowMs, readOnly: false, skipSetup: true);
    }

    /// <summary>Read-only view of already-placed tactical bodies for projection slices; never mutates state or rolls dice.</summary>
    public static TacticalWorld? OpenReadOnly(CampaignContext context, long nowMs) =>
        OpenReadOnlyForArea(context, context.Campaign.Area.QualifiedId, nowMs);

    /// <summary>Read-only view of already-persisted tactical bodies in an explicit <paramref name="areaId"/>; never mutates state or spawns unvisited areas.</summary>
    public static TacticalWorld? OpenReadOnlyForArea(CampaignContext context, string areaId, long nowMs)
    {
        if (TacticsArea.Find(context.Definitions, areaId) is not TacticsArea setup)
        {
            return null;
        }

        TacticsState? tactics = TacticsDomain.Find(context.State);
        if (tactics is null || !tactics.Areas.ContainsKey(areaId))
        {
            return null;
        }

        return new TacticalWorld(context, setup, nowMs, readOnly: true);
    }

    public TacticalBody? Body(string id) => _bodies.GetValueOrDefault(id);

    public BodyPlacement PlacementOf(TacticalBody body) => Setup.ResolvePlacement(body.Id, _state, Campaign)!;

    public IEnumerable<TacticalBody> Bodies => _bodies.Values;

    /// <summary>0-based index into <see cref="CampaignState.Party"/> of the active pointman.</summary>
    internal int ActiveLeaderIndex => Campaign.Party.Count == 0 ? 0 : TacticsDomain.LeaderIndex(Campaign.Party, _state.ActiveLeaderId);

    /// <summary>Whether non-pointman party members spawn as physical 3D companion bodies in this area.</summary>
    internal bool CompanionsActive => IsContinuous && Setup.Companions is { Enabled: true } && PartyHere;

    /// <summary>
    /// Starts a step (or dodge) of <paramref name="body"/> toward <paramref name="direction"/>
    /// at <see cref="NowMs"/>, facing <paramref name="facing"/> when it arrives. Returns
    /// why it can't, or null when it started.
    /// </summary>
    public string? StartStep(TacticalBody body, Facing direction, string kind, Facing facing, int? durationOverride = null, bool checkLock = true, bool fromScript = false)
    {
        BodyPlacement placement = PlacementOf(body);
        if (body.Motion is BodyMotion busy)
        {
            return $"{placement.Name} is still in a {busy.Kind} until {busy.EndMs} ms.";
        }

        if (checkLock && MayMoveReason(body, placement, kind, direction, fromScript) is string locked)
        {
            return locked;
        }

        int? duration = durationOverride ?? (kind == "dodge" ? placement.DodgeMs : placement.StepMs);
        if (duration is not int ms)
        {
            return $"{placement.Name} can't dodge.";
        }

        AreaMap map = _context.Runner.Grid.Map(Area);
        (int toX, int toY) = map.StepFrom(body.X, body.Y, direction);
        if (placement.Party && !map.Wrap && !map.Contains(toX, toY)
            && _context.Runner.Interactions.TryCrossSectorExit(Area, direction, _context.Dice, _context.FactSink))
        {
            return null;
        }

        if (!_context.Runner.TacticalEdgeOpen(Area, body.X, body.Y, direction, placement.Party))
        {
            return $"a wall blocks {placement.Name}'s way {Facings.Name(direction)}.";
        }

        if (placement.Party && _context.Runner.Doors.BlockedStepReason(Area, body.X, body.Y, direction) is string doorBlocked)
        {
            return doorBlocked;
        }

        if (Crossing(body, toX, toY) is TacticalBody oncoming)
        {
            return $"{PlacementOf(oncoming).Name} is coming through from [{toX}, {toY}].";
        }

        (IReadOnlyList<string>? slots, string? why) = Fit(body, toX, toY);
        if (slots is null)
        {
            return why;
        }

        BodyPose from = body.Pose;
        body.Motion = new BodyMotion(kind, toX, toY, facing, slots, NowMs, NowMs + ms);
        body.WaitOrder = null;
        _context.Emit(new BodyMotionFact(Area.QualifiedId, body.Id, placement.Name, kind, from, body.Destination!, NowMs, ms, VisibleToParty: IsMotionVisibleToParty(body, placement, from, body.Destination)));
        return null;
    }

    /// <summary>Starts a grid-legal timed step requested by a module script operation.</summary>
    public string? StepFromScript(string bodyId, string directionName, int? speedMs, bool ignoreLock)
    {
        if (Body(bodyId) is not TacticalBody body)
        {
            return $"there is no body called '{bodyId}' in this area.";
        }

        Facing? resolved = directionName.ToLowerInvariant() switch
        {
            "forward" => body.Facing,
            "back" => Facings.Turn(body.Facing, 2),
            "left" => Facings.Turn(body.Facing, -1),
            "right" => Facings.Turn(body.Facing, 1),
            "north" => Facing.North,
            "east" => Facing.East,
            "south" => Facing.South,
            "west" => Facing.West,
            _ => null,
        };
        if (resolved is not Facing direction)
        {
            return $"'{directionName}' is not a step direction (forward, back, left, right, north, east, south, west).";
        }

        if (speedMs is int ms && ms < 1)
        {
            return "speed_ms must be at least 1 ms.";
        }

        return StartStep(body, direction, "step", body.Facing, durationOverride: speedMs, checkLock: !ignoreLock, fromScript: true);
    }

    /// <summary>Interrupts an actor's or body's interruptible timed action from a module script operation.</summary>
    public string? InterruptFromScript(string? actorId, string? bodyId)
    {
        if (actorId is not null)
        {
            foreach (TacticalBody candidate in _bodies.Values)
            {
                if (ActorsOf(candidate).FirstOrDefault(a => a.Id.Equals(actorId, StringComparison.OrdinalIgnoreCase)) is Actor found)
                {
                    Interrupt(candidate, found.Id, "order", null);
                    return null;
                }
            }

            return $"there is no actor called '{actorId}' in this area.";
        }

        if (bodyId is not null)
        {
            if (Body(bodyId) is not TacticalBody body)
            {
                return $"there is no body called '{bodyId}' in this area.";
            }

            Interrupt(body, null, "order", null);
            return null;
        }

        return "interrupt_action needs actor or body.";
    }

    /// <summary>Starts a turn of <paramref name="quarterTurns"/> (negative is left; 2 is around). A body that turns in 0 ms faces the new way at once.</summary>
    public string? StartTurn(TacticalBody body, int quarterTurns)
    {
        BodyPlacement placement = PlacementOf(body);
        if (body.Motion is BodyMotion busy)
        {
            return $"{placement.Name} is still in a {busy.Kind} until {busy.EndMs} ms.";
        }

        Facing facing = Facings.Turn(body.Facing, quarterTurns);
        if (MayMoveReason(body, placement, "turn", facing) is string locked)
        {
            return locked;
        }

        int ms = placement.TurnMs * Math.Abs(quarterTurns);
        BodyPose from = body.Pose;
        body.Motion = new BodyMotion("turn", body.X, body.Y, facing, body.Slots.ToList(), NowMs, NowMs + ms);
        _context.Emit(new BodyMotionFact(Area.QualifiedId, body.Id, placement.Name, "turn", from, body.Destination!, NowMs, ms, VisibleToParty: IsMotionVisibleToParty(body, placement)));
        if (ms == 0)
        {
            Commit(body);
        }

        return null;
    }

    /// <summary>
    /// While turns on the map hold the clock, the party's step or turn is done as soon as it starts: a turn is free, and a
    /// step takes its time from the round's movement.
    /// </summary>
    internal void MoveWhileHeld(TacticalBody body)
    {
        if (body.Motion is not BodyMotion motion || !TacticsPacing.IsHoldingClock(_context.Runner))
        {
            return;
        }

        Commit(body);
        if (motion.Kind != "turn")
        {
            TacticsPacing.SpendMovement(_context.Runner, Math.Max(1, motion.EndMs - motion.StartMs), _context.Dice, _context.FactSink);
        }
    }

    /// <summary>Asks <see cref="Sdk.TacticsHooks.MayMove"/> whether <paramref name="body"/> may start a move now; returns the refusal reason or null.</summary>
    private string? MayMoveReason(TacticalBody body, BodyPlacement placement, string kind, Facing direction, bool fromScript = false)
    {
        bool reforming = placement.Party && PartyFormation.Of(_context)?.State.Change is not null;
        Sdk.MayMoveQuery query = new(Area.QualifiedId, body.Id, placement.Party, kind, Facings.Name(direction), reforming, NowMs, fromScript);
        string? reason = _context.Rules.Domains.Ask(Sdk.TacticsHooks.MayMove, _context, query)?.Reason;
        return string.IsNullOrWhiteSpace(reason) ? null : reason;
    }

    /// <summary>
    /// Pushes <paramref name="id"/> a cell toward <paramref name="direction"/>, cutting short
    /// what it was doing. It lands at once when the edge is open and a slot fits it.
    /// </summary>
    public void Knockback(string id, Facing direction, int durationMs)
    {
        if (Body(id) is not TacticalBody body)
        {
            return;
        }

        BodyPlacement placement = PlacementOf(body);
        Interrupt(body, null, "knockback", null);
        Cancel(body, "knockback");
        (int toX, int toY) = _context.Runner.Grid.Map(Area).StepFrom(body.X, body.Y, direction);
        (IReadOnlyList<string>? slots, _) = _context.Runner.TacticalEdgeOpen(Area, body.X, body.Y, direction, party: false) && Crossing(body, toX, toY) is null
            ? Fit(body, toX, toY)
            : (null, null);
        if (slots is null)
        {
            _context.Emit(new TextFact($"{placement.Name} is slammed against the way {Facings.Name(direction)} and holds its ground."));
            return;
        }

        BodyPose from = body.Pose;
        BodyPose to = new(toX, toY, Facings.Name(body.Facing), slots);
        _context.Emit(new BodyMotionFact(Area.QualifiedId, body.Id, placement.Name, "knockback", from, to, NowMs, durationMs, VisibleToParty: IsMotionVisibleToParty(body, placement, from, to)));
        if (placement.Party)
        {
            if (_context.StepParty(direction))
            {
                body.Slots = slots.ToList();
            }

            SyncParty();
            return;
        }

        (body.X, body.Y, body.Slots) = (toX, toY, slots.ToList());
        body.WaitOrder = null;
        KeepPlace(body);
        _context.PressPlates(Area);
    }

    /// <summary>The party body's held inputs: when it isn't moving, the first held one starts.</summary>
    public void Held(IReadOnlySet<string> held)
    {
        if (IsContinuous)
        {
            return;
        }

        if (Setup.Party is not BodyPlacement party || Body(party.Id) is not TacticalBody body || body.Motion is not null)
        {
            return;
        }

        string? input = TacticsDomain.HeldInputs.FirstOrDefault(held.Contains);
        switch (input)
        {
            case "forward" or "back" or "strafe-left" or "strafe-right":
                int turns = input switch { "forward" => 0, "back" => 2, "strafe-left" => -1, _ => 1 };
                StartStep(body, Facings.Turn(body.Facing, turns), "step", body.Facing);
                break;
            case "left" or "right":
                StartTurn(body, input == "left" ? -1 : 1);
                break;
        }
    }

    /// <summary>Bodies with a route that aren't moving start their next step; waiting bodies go first, oldest first, then by ID.</summary>
    public void WalkRoutes()
    {
        WalkPeople();
        List<TacticalBody> walkers = _bodies.Values
            .Where(body => body.Motion is null && PlacementOf(body).Route.Count > 1 && Patrols(body))
            .OrderBy(body => body.WaitOrder ?? long.MaxValue)
            .ThenBy(body => body.Id, StringComparer.Ordinal)
            .ToList();
        foreach (TacticalBody body in walkers)
        {
            IReadOnlyList<(int X, int Y)> route = PlacementOf(body).Route;
            body.RouteNext %= route.Count;
            if (route[body.RouteNext] == (body.X, body.Y))
            {
                body.RouteNext = (body.RouteNext + 1) % route.Count;
            }

            (int X, int Y) target = route[body.RouteNext];
            Facing direction = target.X != body.X
                ? (target.X > body.X ? Facing.East : Facing.West)
                : (target.Y > body.Y ? Facing.South : Facing.North);
            if (StartStep(body, direction, "step", direction) is string why && body.WaitOrder is null)
            {
                body.WaitOrder = _state.NextWait++;
                BodyPlacement placement = PlacementOf(body);
                bool visible = IsMotionVisibleToParty(body, placement);
                _context.Emit(new BodyBlockedFact(Area.QualifiedId, body.Id, placement.Name, target.X, target.Y, why.TrimEnd('.'), NowMs, visible));
            }
        }
    }

    /// <summary>
    /// Commits every motion that ends by <paramref name="endMs"/>, in end-time order, and
    /// cuts short the steps whose way closed while they were under way.
    /// </summary>
    public void Move(long endMs)
    {
        long startMs = NowMs;
        foreach (TacticalBody body in _bodies.Values.Where(body => body.Motion is not null).OrderBy(body => body.Motion!.EndMs).ThenBy(body => body.Id, StringComparer.Ordinal).ToList())
        {
            if (SimulationHalted)
            {
                break;
            }

            if (body.Motion is not BodyMotion motion || !_bodies.ContainsKey(body.Id))
            {
                continue;
            }

            if (motion.EndMs <= endMs)
            {
                _state.NowMs = motion.EndMs;
                Commit(body);
                continue;
            }

            if (motion.Kind != "turn" && !PlacementOf(body).Party && !_context.Runner.TacticalEdgeOpen(Area, body.X, body.Y, Direction(body, motion), party: false))
            {
                _state.NowMs = endMs;
                Cancel(body, "blocked");
            }
        }

        if (!SimulationHalted && IsContinuous)
        {
            StepContinuousCrowd(startMs, endMs);
        }

        ExpireFallen(endMs);
        _state.NowMs = endMs;
    }

    private void Commit(TacticalBody body)
    {
        BodyMotion motion = body.Motion!;
        BodyPlacement placement = PlacementOf(body);
        body.Motion = null;
        if (motion.Kind == "turn")
        {
            body.Facing = motion.Facing;
            if (placement.Party)
            {
                _context.Runner.FaceParty(motion.Facing);
            }

            _context.Emit(new BodyArrivedFact(Area.QualifiedId, body.Id, placement.Name, motion.Kind, body.Pose, NowMs, VisibleToParty: IsMotionVisibleToParty(body, placement)));
            return;
        }

        BodyPose intended = new(motion.X, motion.Y, Facings.Name(motion.Facing), motion.Slots);
        Facing direction = Direction(body, motion);
        (int fromX, int fromY) = (body.X, body.Y);
        if (placement.Party)
        {
            if (_context.StepParty(direction))
            {
                (body.X, body.Y, body.Slots) = (motion.X, motion.Y, motion.Slots.ToList());
                body.Facing = Campaign.Facing;
                _context.Emit(new BodyArrivedFact(Area.QualifiedId, body.Id, placement.Name, motion.Kind, body.Pose, NowMs));
                SyncParty();
                if (!Over && _bodies.ContainsKey(body.Id))
                {
                    RaiseBodyMoved(body, placement, fromX, fromY, blocked: false, aheadCell: _context.Runner.Grid.Map(Area).StepFrom(body.X, body.Y, direction));
                    Meet(body);
                }

                return;
            }
            else if (Campaign.Area == Area && (Campaign.X, Campaign.Y) == (fromX, fromY))
            {
                _context.Emit(new BodyCancelledFact(Area.QualifiedId, body.Id, placement.Name, motion.Kind, body.Pose, intended, "blocked", NowMs));
                SyncParty();
                RaiseBodyMoved(body, placement, fromX, fromY, blocked: true, aheadCell: (motion.X, motion.Y));
                return;
            }

            SyncParty();
            return;
        }

        if (!_context.Runner.TacticalEdgeOpen(Area, body.X, body.Y, direction, party: false))
        {
            _context.Emit(new BodyCancelledFact(Area.QualifiedId, body.Id, placement.Name, motion.Kind, body.Pose, intended, "blocked", NowMs, VisibleToParty: IsMotionVisibleToParty(body, placement, body.Pose, intended)));
            RaiseBodyMoved(body, placement, fromX, fromY, blocked: true, aheadCell: (motion.X, motion.Y));
            return;
        }

        BodyPose beforeMove = body.Pose;
        (body.X, body.Y, body.Facing, body.Slots) = (motion.X, motion.Y, motion.Facing, motion.Slots.ToList());
        KeepPlace(body);
        _context.Emit(new BodyArrivedFact(Area.QualifiedId, body.Id, placement.Name, motion.Kind, body.Pose, NowMs, VisibleToParty: IsMotionVisibleToParty(body, placement, beforeMove, body.Pose)));
        if (fromX != body.X || fromY != body.Y)
        {
            GridExploration.CommitMoverMovement(
                _context.Runner,
                MoverOf(body),
                Area,
                new WorldPoint(Area.QualifiedId, fromX, fromY, 0.0),
                new WorldPoint(Area.QualifiedId, body.X, body.Y, 0.0),
                [(body.X, body.Y)],
                1.0,
                continuous: false,
                _context.Dice,
                _context.FactSink);
        }
        if (!Over && _bodies.ContainsKey(body.Id))
        {
            RaiseBodyMoved(body, placement, fromX, fromY, blocked: false, aheadCell: _context.Runner.Grid.Map(Area).StepFrom(body.X, body.Y, direction));
            Meet(body);
        }
    }

    private void Cancel(TacticalBody body, string reason)
    {
        if (body.Motion is not BodyMotion motion)
        {
            return;
        }

        body.Motion = null;
        BodyPose intended = new(motion.X, motion.Y, Facings.Name(motion.Facing), motion.Slots);
        BodyPlacement placement = PlacementOf(body);
        _context.Emit(new BodyCancelledFact(Area.QualifiedId, body.Id, placement.Name, motion.Kind, body.Pose, intended, reason, NowMs, VisibleToParty: IsMotionVisibleToParty(body, placement, body.Pose, intended)));
        if (motion.Kind != "turn" && reason == "blocked")
        {
            RaiseBodyMoved(body, placement, body.X, body.Y, blocked: true, aheadCell: (motion.X, motion.Y));
        }
    }

    private void RaiseBodyMoved(TacticalBody body, BodyPlacement placement, int fromX, int fromY, bool blocked, (int X, int Y) aheadCell)
    {
        string? contact = FindContactBody(body, placement.Faction, aheadCell.X, aheadCell.Y);
        _context.Raise(Sdk.TacticsHooks.BodyMoved, new Sdk.BodyMovedRaised(
            Area.QualifiedId,
            body.Id,
            placement.Party,
            new Sdk.BoardPoint(fromX, fromY),
            new Sdk.BoardPoint(body.X, body.Y),
            Facings.Name(body.Facing),
            blocked,
            contact,
            NowMs));
    }

    private string? FindContactBody(TacticalBody mover, string faction, int cellX, int cellY)
    {
        foreach (TacticalBody other in _bodies.Values)
        {
            if (other == mover || other.X != cellX || other.Y != cellY)
            {
                continue;
            }

            string otherFaction = PlacementOf(other).Faction;
            if (otherFaction != faction && otherFaction != "neutral")
            {
                return other.Id;
            }
        }

        return null;
    }

    private static Facing Direction(TacticalBody body, BodyMotion motion) =>
        motion.X != body.X
            ? (motion.X > body.X ? Facing.East : Facing.West)
            : (motion.Y > body.Y ? Facing.South : Facing.North);

    /// <summary>
    /// Places the bodies the area's tactics declare that aren't placed yet, in their declared
    /// order. A body whose starting cell has no room for it (the party stands there, or a
    /// body that got there first) isn't placed until there is. The party body is placed
    /// only while the party is here, where the party stands (see <see cref="Claim"/>).
    /// </summary>
    private void Place()
    {
        CheckAreaRespawnAndSpawns();
        bool continuous = IsContinuous;
        foreach (BodyPlacement placement in Setup.Placements)
        {
            if (_bodies.ContainsKey(placement.Id) || Defeated(placement.Id) || Abandoned(placement))
            {
                continue;
            }

            if (placement.Party)
            {
                if (PartyHere)
                {
                    TacticalBody party = new(placement.Id) { X = Campaign.X, Y = Campaign.Y, Facing = Campaign.Facing };
                    if (continuous && ContinuousWorldDomain.ActivePose(Campaign) is WorldPose cPose)
                    {
                        party.SetWorldPose(cPose.Point.X, cPose.Point.Y, cPose.Point.Z, cPose.Yaw);
                        party.Slots = [_layout.Slots[0].Id];
                        _bodies[placement.Id] = party;
                    }
                    else
                    {
                        _bodies[placement.Id] = party;
                        party.Slots = Claim(party);
                    }
                }

                continue;
            }

            if (continuous)
            {
                SpatialVec3 pos = placement.Pos ?? new SpatialVec3((placement.At?.X ?? 0) + 0.5, (placement.At?.Y ?? 0) + 0.5, 0.0);
                double yaw = placement.Yaw ?? ((int)placement.Facing * 90.0);
                TacticalBody cBody = new(placement.Id) { Slots = [_layout.Slots[0].Id] };
                cBody.SetWorldPose(pos.X, pos.Y, pos.Z, yaw);
                _bodies[placement.Id] = cBody;
                continue;
            }

            TacticalBody body = new(placement.Id) { X = placement.At!.Value.X, Y = placement.At.Value.Y, Facing = placement.Facing };
            if (Fit(body, body.X, body.Y).Slots is IReadOnlyList<string> slots)
            {
                body.Slots = slots.ToList();
                _bodies[placement.Id] = body;
            }
        }

        if (_state.DynamicBodies.TryGetValue(Area.QualifiedId, out SortedDictionary<string, DynamicBodyRecord>? dynBodies))
        {
            foreach ((string dynId, DynamicBodyRecord rec) in dynBodies)
            {
                if (_bodies.ContainsKey(dynId) || Defeated(dynId) || Setup.ResolvePlacement(dynId, _state) is not BodyPlacement placement || Abandoned(placement))
                {
                    continue;
                }

                if (continuous)
                {
                    TacticalBody cBody = new(dynId) { Slots = [_layout.Slots[0].Id] };
                    cBody.SetWorldPose(rec.X, rec.Y, rec.Z, rec.Yaw);
                    _bodies[dynId] = cBody;
                }
                else
                {
                    TacticalBody gBody = new(dynId) { X = (int)Math.Floor(rec.X), Y = (int)Math.Floor(rec.Y), Facing = rec.Facing };
                    if (Fit(gBody, gBody.X, gBody.Y).Slots is IReadOnlyList<string> slots)
                    {
                        gBody.Slots = slots.ToList();
                        _bodies[dynId] = gBody;
                    }
                }
            }
        }
    }

    /// <summary>Spawns and persists a runtime tactical body (<c>spawn_body</c>) into the current tactical area.</summary>
    public TacticalBody SpawnDynamicBody(DynamicBodyRecord record, string? explicitId = null)
    {
        string areaId = Area.QualifiedId;
        if (!_state.DynamicBodies.TryGetValue(areaId, out SortedDictionary<string, DynamicBodyRecord>? areaDyn))
        {
            areaDyn = new SortedDictionary<string, DynamicBodyRecord>(StringComparer.Ordinal);
            _state.DynamicBodies[areaId] = areaDyn;
        }

        string bodyId;
        if (!string.IsNullOrWhiteSpace(explicitId))
        {
            bodyId = explicitId.Trim();
            if (_bodies.ContainsKey(bodyId))
            {
                bodyId = $"{bodyId}_{_state.NextDynamicBody++}";
            }
        }
        else
        {
            bodyId = $"spawn_{_state.NextDynamicBody++}";
            while (_bodies.ContainsKey(bodyId))
            {
                bodyId = $"spawn_{_state.NextDynamicBody++}";
            }
        }

        areaDyn[bodyId] = record;
        if (_state.Defeated.TryGetValue(areaId, out SortedSet<string>? defeated))
        {
            defeated.Remove(bodyId);
        }

        TacticalBody body;
        if (IsContinuous)
        {
            body = new TacticalBody(bodyId) { Slots = [_layout.Slots[0].Id] };
            body.SetWorldPose(record.X, record.Y, record.Z, record.Yaw);
            _bodies[bodyId] = body;
        }
        else
        {
            body = new TacticalBody(bodyId)
            {
                X = (int)Math.Floor(record.X),
                Y = (int)Math.Floor(record.Y),
                Facing = record.Facing,
            };
            body.Slots = Fit(body, body.X, body.Y).Slots?.ToList() ?? [_layout.Slots[0].Id];
            _bodies[bodyId] = body;
        }

        Muster();
        return body;
    }

    /// <summary>
    /// Keeps the party body where the party is: it leaves the area with the party, and
    /// when something else moved the party (an event, a teleport) its motion is cut short
    /// and it stands where the party now stands.
    /// </summary>
    private void SyncParty()
    {
        if (Setup.Party is not BodyPlacement party)
        {
            return;
        }

        if (!PartyHere)
        {
            _bodies.Remove(party.Id);
            return;
        }

        if (Body(party.Id) is not TacticalBody body)
        {
            Place();
            return;
        }

        if (IsContinuous && ContinuousWorldDomain.ActivePose(Campaign) is WorldPose cPose)
        {
            body.SetWorldPose(cPose.Point.X, cPose.Point.Y, cPose.Point.Z, cPose.Yaw);
            if (CompanionsActive)
            {
                SyncCompanions(body);
            }

            return;
        }

        if ((body.X, body.Y) != (Campaign.X, Campaign.Y))
        {
            Cancel(body, "moved");
            (body.X, body.Y) = (Campaign.X, Campaign.Y);
            body.Slots = Claim(body);
        }

        if (body.Motion is null || body.Motion.Kind != "turn")
        {
            body.Facing = Campaign.Facing;
        }
    }

    /// <summary>Maintains one physical 3D companion body (<c>party_member_&lt;character id&gt;</c>) per non-pointman party member.</summary>
    private void SyncCompanions(TacticalBody leaderBody)
    {
        if (Campaign.Party.Count == 0 || Setup.Companions is not { Enabled: true } comp)
        {
            return;
        }

        // Whoever leads now keeps leading when the party is reordered.
        Characters.Character leader = Campaign.Party[ActiveLeaderIndex];
        _state.ActiveLeaderId = leader.Id;

        // Remove the companion bodies of the leader and of anyone who left the party.
        foreach (TacticalBody stale in _bodies.Values.ToList())
        {
            if (!TacticsArea.TryParseCompanionBodyId(stale.Id, out string characterId))
            {
                continue;
            }

            if (characterId == leader.Id)
            {
                MoveActorState(leader.Id, stale, leaderBody);
                _bodies.Remove(stale.Id);
            }
            else if (Campaign.Party.All(member => member.Id != characterId))
            {
                _bodies.Remove(stale.Id);
            }
        }

        SpatialVec3 leaderPos = WorldPosOf(leaderBody);
        double leaderYaw = YawOf(leaderBody);
        double rad = leaderYaw * (Math.PI / 180.0);
        double fwdX = Math.Sin(rad);
        double fwdY = -Math.Cos(rad);
        double rightX = Math.Cos(rad);
        double rightY = Math.Sin(rad);

        List<SpatialVec3> occupied = [leaderPos];
        foreach ((string existingId, TacticalBody existingBody) in _bodies)
        {
            if (TacticsArea.TryParseCompanionBodyId(existingId, out _))
            {
                occupied.Add(WorldPosOf(existingBody));
            }
        }

        foreach (Characters.Character member in Campaign.Party)
        {
            if (member == leader)
            {
                continue;
            }

            string compId = TacticsArea.CompanionBodyId(member.Id);
            if (_bodies.ContainsKey(compId))
            {
                continue;
            }

            if (Setup.ResolvePlacement(compId, _state, Campaign) is not BodyPlacement placement)
            {
                continue;
            }

            (double lat, double back) = placement.CompanionSlot!.Value;
            SpatialVec3 spawnPos = FindPassableRegroupPoint(leaderPos, fwdX, fwdY, rightX, rightY, lat, back, placement, occupied);
            TacticalBody compBody = new(compId) { Slots = [_layout.Slots[0].Id] };
            compBody.SetWorldPose(spawnPos.X, spawnPos.Y, spawnPos.Z, leaderYaw);
            _bodies[compId] = compBody;
            MoveActorState(member.Id, leaderBody, compBody);
            occupied.Add(spawnPos);
            _state.VisualVersion++;
        }
    }

    /// <summary>Takes a character's action in progress and cooldowns along to the body they now act through.</summary>
    private static void MoveActorState(string characterId, TacticalBody from, TacticalBody to)
    {
        if (from.Actors.Remove(characterId, out ActorState? state))
        {
            to.Actors[characterId] = state;
        }
    }

    /// <summary>
    /// Swaps the active pointman to <paramref name="targetIndex"/> (0-based into <see cref="CampaignState.Party"/>).
    /// In continuous-3D areas with companions enabled, moves camera/player control to the chosen squadmate's
    /// 3D pose while transitioning the previous pointman into a physical companion body at the old camera pose.
    /// Returns a refusal reason, or null on success.
    /// </summary>
    public string? SwapLeader(int targetIndex, bool allowDowned = false)
    {
        if (Campaign.Party.Count == 0)
        {
            return "there is no active party.";
        }

        if (targetIndex < 0 || targetIndex >= Campaign.Party.Count)
        {
            return $"party member {targetIndex + 1} does not exist (1..{Campaign.Party.Count}).";
        }

        Characters.Character nextLeader = Campaign.Party[targetIndex];
        if (!allowDowned && Combat.DefeatedRule.Holds(_context.Rules, nextLeader))
        {
            return $"{nextLeader.Name} is down and cannot take point.";
        }

        Characters.Character oldLeader = Campaign.Party[ActiveLeaderIndex];
        if (oldLeader == nextLeader)
        {
            _state.ActiveLeaderId = nextLeader.Id;
            _context.Emit(new TextFact($"{nextLeader.Name} is already on point."));
            return null;
        }

        TacticalBody? partyBody = Setup.Party is BodyPlacement pPlace ? Body(pPlace.Id) : null;
        WorldPose? oldPose = ContinuousWorldDomain.ActivePose(Campaign);
        SpatialVec3 oldPos = oldPose is WorldPose wp
            ? new SpatialVec3(wp.Point.X, wp.Point.Y, wp.Point.Z)
            : partyBody is not null
                ? WorldPosOf(partyBody)
                : new SpatialVec3(Campaign.X + 0.5, Campaign.Y + 0.5, 0.0);
        double oldYaw = oldPose?.Yaw ?? (partyBody is not null ? YawOf(partyBody) : (int)Campaign.Facing * 90.0);

        SpatialVec3 newPos = oldPos;
        double newYaw = oldYaw;
        string targetCompId = TacticsArea.CompanionBodyId(nextLeader.Id);
        if (CompanionsActive && _bodies.TryGetValue(targetCompId, out TacticalBody? targetBody))
        {
            newPos = WorldPosOf(targetBody);
            newYaw = YawOf(targetBody);
            if (partyBody is not null)
            {
                MoveActorState(nextLeader.Id, targetBody, partyBody);
            }

            _bodies.Remove(targetCompId);
        }

        _state.ActiveLeaderId = nextLeader.Id;

        // Keep hotbar active member synced with the new pointman.
        HotbarDomain.StateOf(Campaign.Domains).ActiveMemberId = nextLeader.Id;

        if (CompanionsActive)
        {
            ContinuousPoseState contPose = ContinuousWorldDomain.StateOf(Campaign.Domains);
            contPose.X = newPos.X;
            contPose.Y = newPos.Y;
            contPose.Z = newPos.Z;
            contPose.Yaw = ContinuousAreaConfig.NormalizeYaw(newYaw);
            Campaign.X = (int)Math.Floor(newPos.X);
            Campaign.Y = (int)Math.Floor(newPos.Y);
            Campaign.Facing = ContinuousAreaConfig.NearestFacing(contPose.Yaw);

            partyBody?.SetWorldPose(newPos.X, newPos.Y, newPos.Z, contPose.Yaw);
            _state.FormationYaw = contPose.Yaw;
            _state.FormationAnchor = (newPos.X, newPos.Y);

            string oldCompId = TacticsArea.CompanionBodyId(oldLeader.Id);
            TacticalBody oldAsCompanion = new(oldCompId) { Slots = [_layout.Slots[0].Id] };
            oldAsCompanion.SetWorldPose(oldPos.X, oldPos.Y, oldPos.Z, oldYaw);
            _bodies[oldCompId] = oldAsCompanion;
            if (partyBody is not null)
            {
                MoveActorState(oldLeader.Id, partyBody, oldAsCompanion);
            }

            Flows.Drowning.Trade(_context, Area, taken: targetCompId, left: oldCompId);
            Flows.Blows.Trade(_context, Area, taken: targetCompId, left: oldCompId);

            _state.VisualVersion++;
        }

        _context.Emit(new TextFact($"Switched pointman to {nextLeader.Name}."));
        return null;
    }

    /// <summary>Finds the visible hostile body closest to the active pointman's crosshair (for <c>squad focus</c>).</summary>
    public TacticalBody? FindCrosshairHostile()
    {
        if (Setup.Party is not BodyPlacement partyPlacement || Body(partyPlacement.Id) is not TacticalBody leader)
        {
            return null;
        }

        SpatialVec3 origin = WorldPosOf(leader);
        double yawRad = YawOf(leader) * (Math.PI / 180.0);
        double fwdX = Math.Sin(yawRad);
        double fwdY = -Math.Cos(yawRad);

        TacticalBody? best = null;
        double bestScore = double.PositiveInfinity;
        foreach (TacticalBody other in _bodies.Values)
        {
            if (other == leader || !IsHostile(leader, other))
            {
                continue;
            }

            if (IsContinuous)
            {
                if (!SeesContinuous(leader, other).Seen)
                {
                    continue;
                }

                SpatialVec3 oPos = WorldPosOf(other);
                double dx = oPos.X - origin.X;
                double dy = oPos.Y - origin.Y;
                double dist = Math.Sqrt((dx * dx) + (dy * dy));
                if (dist > 32.0)
                {
                    continue;
                }

                double dot = dist > 1e-4 ? Math.Clamp(((dx * fwdX) + (dy * fwdY)) / dist, -1.0, 1.0) : 1.0;
                double angleDeg = Math.Acos(dot) * (180.0 / Math.PI);
                double score = angleDeg + (dist * 0.6);
                if (score < bestScore)
                {
                    bestScore = score;
                    best = other;
                }
            }
            else if (Sees(leader, other).Seen)
            {
                double score = Steps(leader, (other.X, other.Y));
                if (score < bestScore)
                {
                    bestScore = score;
                    best = other;
                }
            }
        }

        return best;
    }

    /// <summary>
    /// The slots the party body takes in its cell. The campaign decides where the party
    /// stands, so bodies that can't share the cell with it make way, in ID order, until it
    /// fits: a body stepping in has its step cut short, a body standing there is displaced.
    /// </summary>
    private List<string> Claim(TacticalBody party)
    {
        foreach (TacticalBody other in _bodies.Values.Where(other => other.Id != party.Id).ToList())
        {
            if (Fit(party, party.X, party.Y).Slots is IReadOnlyList<string> fits)
            {
                return fits.ToList();
            }

            if ((other.X, other.Y) == (party.X, party.Y))
            {
                Displace(other, party);
            }
            else if (other.Motion is BodyMotion motion && motion.Kind != "turn" && (motion.X, motion.Y) == (party.X, party.Y))
            {
                Cancel(other, "displaced");
            }
        }

        return Fit(party, party.X, party.Y).Slots!.ToList();
    }

    /// <summary>
    /// Moves <paramref name="body"/> at once out of the cell <paramref name="party"/> took, to
    /// the nearest cell it can walk to and fits in (nearer first, then north, east, south,
    /// west). With nowhere to go it leaves the area until its starting cell has room again.
    /// </summary>
    private void Displace(TacticalBody body, TacticalBody party)
    {
        Cancel(body, "displaced");
        BodyPlacement placement = PlacementOf(body);
        BodyPose from = body.Pose;
        AreaMap map = _context.Runner.Grid.Map(Area);
        HashSet<(int X, int Y)> seen = [(body.X, body.Y)];
        Queue<(int X, int Y)> frontier = new([(body.X, body.Y)]);
        while (frontier.Count > 0)
        {
            (int x, int y) = frontier.Dequeue();
            foreach (Facing direction in new[] { Facing.North, Facing.East, Facing.South, Facing.West })
            {
                (int nextX, int nextY) = map.StepFrom(x, y, direction);
                if (!_context.Runner.TacticalEdgeOpen(Area, x, y, direction, party: false) || !seen.Add((nextX, nextY)))
                {
                    continue;
                }

                if ((nextX, nextY) != (party.X, party.Y) && Fit(body, nextX, nextY).Slots is IReadOnlyList<string> slots)
                {
                    (body.X, body.Y, body.Slots) = (nextX, nextY, slots.ToList());
                    body.WaitOrder = null;
                    _context.Emit(new BodyMotionFact(Area.QualifiedId, body.Id, placement.Name, "displaced", from, body.Pose, NowMs, 0, VisibleToParty: IsMotionVisibleToParty(body, placement, from, body.Pose)));
                    _context.PressPlates(Area);
                    return;
                }

                frontier.Enqueue((nextX, nextY));
            }
        }

        _bodies.Remove(body.Id);
        Disband(body);
        _context.Emit(new TextFact($"{placement.Name} is crowded out of the area."));
    }

    /// <summary>
    /// Whether <paramref name="body"/>'s motion is visible to the party (the party/companion itself, or seen by the
    /// party leader or an active companion without leaking off-screen patrol coordinates through walls or fog of war).
    /// </summary>
    private bool IsMotionVisibleToParty(TacticalBody body, BodyPlacement placement, BodyPose? from = null, BodyPose? to = null)
    {
        if (placement.Party || TacticsArea.TryParseCompanionBodyId(body.Id, out _))
        {
            return true;
        }

        if (Setup.Party is not BodyPlacement partyPlacement || !_bodies.TryGetValue(partyPlacement.Id, out TacticalBody? partyBody))
        {
            return true;
        }

        (bool dark, int? sightRadius) = _context.Runner.Lighting.EffectiveTacticalSightLimit(Area);

        List<TacticalBody> observers = [partyBody];
        foreach (TacticalBody candidate in _bodies.Values)
        {
            if (candidate != partyBody
                && TacticsArea.TryParseCompanionBodyId(candidate.Id, out _)
                && ActorsOf(candidate).Any(actor => !Down(actor)))
            {
                observers.Add(candidate);
            }
        }

        bool WithinSightRadius(TacticalBody observer, int x, int y)
        {
            if (dark)
            {
                return observer.X == x && observer.Y == y;
            }

            if (sightRadius is not int limit || limit <= 0)
            {
                return true;
            }

            double dx = observer.HasWorldPose ? (x + 0.5) - observer.WorldX!.Value : x - observer.X;
            double dy = observer.HasWorldPose ? (y + 0.5) - observer.WorldY!.Value : y - observer.Y;
            return (dx * dx) + (dy * dy) <= (double)limit * limit;
        }

        bool SeesGridCell(TacticalBody observer, int tx, int ty)
        {
            if (!WithinSightRadius(observer, tx, ty))
            {
                return false;
            }

            if (IsContinuous)
            {
                WorldPoint targetPoint = new(Area.QualifiedId, tx + 0.5, ty + 0.5, CenterPointOf(body).Z);
                return _context.Runner.World.InSight(EyePointOf(observer), targetPoint);
            }

            if ((observer.X, observer.Y) == (tx, ty))
            {
                return true;
            }

            (List<(int X, int Y)> cells, bool blocked) = Line(observer.X, observer.Y, tx, ty);
            if (blocked)
            {
                return false;
            }

            foreach ((int x, int y) in cells)
            {
                if ((x, y) == (tx, ty))
                {
                    return !Flows.FlowsDomain.HiddenOnGrid(_context.Runner, Area, (observer.X, observer.Y), (tx, ty));
                }

                if (_bodies.Values.FirstOrDefault(other => other != observer && other != body && (other.X, other.Y) == (x, y) && Stops(other, "sight")) is not null)
                {
                    return false;
                }
            }

            return false;
        }

        foreach (TacticalBody observer in observers)
        {
            if (WithinSightRadius(observer, body.X, body.Y) && CanSeePartyTargetCached(observer, body))
            {
                return true;
            }

            if (from is not null && (from.X != body.X || from.Y != body.Y) && SeesGridCell(observer, from.X, from.Y))
            {
                return true;
            }

            if (to is not null && (to.X != body.X || to.Y != body.Y) && SeesGridCell(observer, to.X, to.Y))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The slots <paramref name="body"/> would take at (x, y) among the bodies standing or arriving there, or why none fit.</summary>
    private (IReadOnlyList<string>? Slots, string? Why) Fit(TacticalBody body, int x, int y)
    {
        BodyPlacement placement = PlacementOf(body);
        HashSet<string> taken = new(StringComparer.Ordinal);
        foreach (TacticalBody other in _bodies.Values.Where(other => other.Id != body.Id))
        {
            bool standing = (other.X, other.Y) == (x, y);
            bool arriving = other.Motion is BodyMotion motion && motion.Kind != "turn" && (motion.X, motion.Y) == (x, y);
            if (!standing && !arriving)
            {
                continue;
            }

            BodyPlacement otherPlacement = PlacementOf(other);
            if (otherPlacement.Faction != placement.Faction)
            {
                return (null, $"{otherPlacement.Name} {(standing ? "holds" : "is taking")} [{x}, {y}].");
            }

            taken.UnionWith(standing ? other.Slots : other.Motion!.Slots);
        }

        List<string> preferred = body.Motion is BodyMotion own && (own.X, own.Y) == (x, y) ? own.Slots.ToList() : body.Slots;
        IReadOnlyList<string>? slots = _layout.Choose(placement.Size, preferred, taken);
        return slots is null ? (null, $"[{x}, {y}] has no room for {placement.Name}.") : (slots, null);
    }

    /// <summary>Another body stepping across the same edge the other way (from (x, y) into <paramref name="body"/>'s cell).</summary>
    private TacticalBody? Crossing(TacticalBody body, int x, int y) =>
        _bodies.Values.FirstOrDefault(other => other.Id != body.Id
            && other.Motion is BodyMotion motion
            && motion.Kind != "turn"
            && (other.X, other.Y) == (x, y)
            && (motion.X, motion.Y) == (body.X, body.Y));
}
