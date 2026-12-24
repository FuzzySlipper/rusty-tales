using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// What an actor's action reaches and sees. A target shape is laid along the actor's
/// body's facing from its cell; a body it reaches is a candidate when it is a foe (or any
/// body, as the shape says) and, if the shape needs sight, seen: the spatial world's line
/// between the two cells reaches it, and no body that blocks sight stands on the way. The
/// select policy, then the hooks, pick one.
/// </summary>
internal sealed partial class TacticalWorld
{
    /// <summary>A body an action's shape reaches, placed relative to the actor's body, and whether the actor sees it.</summary>
    internal sealed record Reach(TacticalBody Body, TargetCandidate Candidate, bool Seen, string? BlockedBy);

    /// <summary>
    /// Where <paramref name="actor"/> stands on its body's formation board, in local
    /// coordinates: a party member's committed position, another member's place in its
    /// group's; 0, 0 for an actor on no board.
    /// </summary>
    internal BoardPoint PositionOf(Actor actor)
    {
        if (actor.Member is Character member && InParty(actor))
        {
            return PartyFormation.PositionOf(_context.Runner, member)?.Point ?? new BoardPoint(0, 0);
        }

        return GroupBoard(actor.Body) is (FormationShape shape, _) && actor.Body.Places.TryGetValue(actor.Id, out string? place) && shape.Position(place) is FormationPosition position
            ? position.Point
            : new BoardPoint(0, 0);
    }

    /// <summary>
    /// How many members who can be struck stand straight ahead of <paramref name="actor"/> on
    /// its body's formation board: the reach cast forward. 0 for an actor on no board.
    /// </summary>
    internal int DepthOf(Actor actor)
    {
        if (actor.Member is Character member && InParty(actor))
        {
            return PartyFormation.DepthOf(_context.Runner, member) ?? 0;
        }

        return GroupBoard(actor.Body) is (FormationShape shape, Dictionary<string, (string Member, bool Strikeable)> holders) && actor.Body.Places.TryGetValue(actor.Id, out string? place) && shape.Position(place) is FormationPosition from
            ? FormationCast.Depth(shape, holders, from)
            : 0;
    }

    /// <summary>Why <paramref name="actor"/> can't reach past the members ahead of it for <paramref name="shape"/>'s depth, or null.</summary>
    private string? OutOfReach(Actor actor, TargetShape shape)
    {
        int depth = DepthOf(actor);
        if (shape.Depth is not int most || depth <= most)
        {
            return null;
        }

        string ahead = depth == 1 ? "1 stands ahead" : $"{depth} stand ahead";
        return most == 0 ? $"it reaches only with nobody standing ahead in the formation ({ahead})" : $"it reaches past at most {most} standing ahead in the formation ({ahead})";
    }

    /// <summary>Whether <paramref name="body"/> stops <paramref name="what"/> (sight or shots) crossing its cell.</summary>
    private bool Stops(TacticalBody body, string what) =>
        !IsBodyDown(body)
        && (!PlacementOf(body).Body.Json.TryGetProperty("blocks", out System.Text.Json.JsonElement blocks)
            || blocks.EnumerateArray().Any(entry => entry.GetString() == what));

    /// <summary>The cells the spatial world's line from (x, y) toward (toX, toY) crosses, and whether something that blocks sight stopped it.</summary>
    private (List<(int X, int Y)> Cells, bool Blocked) Line(int x, int y, int toX, int toY)
    {
        SightLine line = _context.Runner.World.Trace(new WorldPoint(Area.QualifiedId, x, y), new WorldPoint(Area.QualifiedId, toX, toY));
        return (line.Points.Select(point => ((int)point.X, (int)point.Y)).ToList(), line.Blocked);
    }

    /// <summary>What stops sight when no body does.</summary>
    private const string Wall = "wall", Smoke = "smoke";

    /// <summary>
    /// Whether <paramref name="from"/> sees <paramref name="to"/>: the line between their cells
    /// reaches it, and no other body that stops sight stands on the way. What is in the way
    /// otherwise: a body's ID, <c>wall</c> or <c>smoke</c>.
    /// </summary>
    internal (bool Seen, string? BlockedBy) Sees(TacticalBody from, TacticalBody to)
    {
        if (IsContinuous)
        {
            return SeesContinuous(from, to);
        }

        if ((from.X, from.Y) == (to.X, to.Y))
        {
            return (true, null);
        }

        (List<(int X, int Y)> cells, bool blocked) = Line(from.X, from.Y, to.X, to.Y);
        foreach ((int x, int y) in cells)
        {
            if ((x, y) == (to.X, to.Y))
            {
                return Flows.FlowsDomain.HiddenOnGrid(_context.Runner, Area, (from.X, from.Y), (to.X, to.Y)) ? (false, Smoke) : (true, null);
            }

            if (_bodies.Values.FirstOrDefault(body => body != from && body != to && (body.X, body.Y) == (x, y) && Stops(body, "sight")) is TacticalBody screen)
            {
                return (false, screen.Id);
            }
        }

        return blocked ? (false, Wall) : (true, null);
    }

    /// <summary>
    /// The bodies <paramref name="shape"/> reaches from <paramref name="actor"/>'s body, nearest first (then nearest
    /// straight ahead, then by ID). <paramref name="named"/> is a body it was told to aim at, foe or not.
    /// </summary>
    internal List<Reach> Reaches(Actor actor, TargetShape shape, string? named = null)
    {
        if (IsContinuous)
        {
            return ReachesContinuous(actor, shape, named);
        }

        TacticalBody self = actor.Body;
        (int aheadX, int aheadY) = Facings.Step(self.Facing);
        (int rightX, int rightY) = Facings.Step(Facings.Turn(self.Facing, 1));
        List<Reach> reaches = [];
        foreach (TacticalBody body in _bodies.Values.Where(body => body != self))
        {
            BodyPlacement placement = PlacementOf(body);
            (int dx, int dy) = (body.X - self.X, body.Y - self.Y);
            int ahead = dx * aheadX + dy * aheadY;
            int side = dx * rightX + dy * rightY;
            if (!shape.Reaches(ahead, side) || (shape.Foes && !MayStrike(actor, body, named)))
            {
                continue;
            }

            (bool seen, string? blockedBy) = Sees(self, body);
            TargetCandidate candidate = new(body.Id, placement.Name, placement.Faction, body.X, body.Y, ahead, side, ahead + Math.Abs(side));
            reaches.Add(new Reach(body, candidate, seen, blockedBy));
        }

        return reaches
            .OrderBy(reach => reach.Candidate.Distance)
            .ThenBy(reach => Math.Abs(reach.Candidate.Side))
            .ThenBy(reach => reach.Body.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The bodies the action may aim at now: those its shape reaches that the actor sees, if the shape needs sight.</summary>
    private List<Reach> Aimable(Actor actor, TargetShape shape, string? named = null) =>
        Reaches(actor, shape, named).Where(reach => reach.Seen || !shape.Sight).ToList();

    /// <summary>The body the action aims at among <paramref name="aimable"/>: its select policy's pick, as the hooks decide.</summary>
    internal string? Select(Actor actor, TimedAction action, IReadOnlyList<Reach> aimable)
    {
        if (aimable.Count == 0)
        {
            return null;
        }

        IEnumerable<Reach> ordered = action.Target!.Select switch
        {
            "farthest" => aimable.OrderByDescending(reach => reach.Candidate.Distance).ThenBy(reach => Math.Abs(reach.Candidate.Side)).ThenBy(reach => reach.Body.Id, StringComparer.Ordinal),
            "centre" => aimable.OrderBy(reach => Math.Abs(reach.Candidate.Side)).ThenBy(reach => reach.Candidate.Distance).ThenBy(reach => reach.Body.Id, StringComparer.Ordinal),
            _ => aimable,
        };
        string byData = ordered.First().Body.Id;
        SelectTargetQuery query = new(
            Area.QualifiedId,
            actor.Body.Id,
            actor.Id,
            PositionOf(actor),
            action.Id,
            Facings.Name(actor.Body.Facing),
            NowMs,
            aimable.Select(reach => reach.Candidate).ToList(),
            byData);
        if (_context.Rules.Domains.Ask(TacticsHooks.SelectTarget, _context, query) is not SelectTargetAnswer answer)
        {
            return byData;
        }

        return answer.Body is null || aimable.Any(reach => reach.Body.Id == answer.Body) ? answer.Body : byData;
    }

    /// <summary>Why <paramref name="actor"/> can't aim <paramref name="action"/> at all now, or null.</summary>
    private string? CantAim(Actor actor, TimedAction action)
    {
        if (action.Target is not TargetShape shape)
        {
            return null;
        }

        if (OutOfReach(actor, shape) is string why)
        {
            return why;
        }

        if (shape.IsAlly)
        {
            return EligibleAllies(actor, shape).Count == 0 ? "no ally in reach" : null;
        }

        if (!shape.RequireTarget)
        {
            return null;
        }

        if (Aimable(actor, shape).Count > 0)
        {
            return null;
        }

        return ContinuousOutsideAimCone(actor, shape) is string outsideName
            ? $"{outsideName} is outside aim cone (turn to face target)"
            : "nothing in reach";
    }

    private string? ContinuousOutsideAimCone(Actor actor, TargetShape shape)
    {
        if (!IsContinuous || shape.IsSphere)
        {
            return null;
        }

        TacticalBody self = actor.Body;
        SpatialVec3 from = WorldPosOf(self);
        HashSet<string> inShapeIds = Reaches(actor, shape).Select(r => r.Body.Id).ToHashSet(StringComparer.Ordinal);
        string? nearestName = null;
        double nearestDist = double.MaxValue;
        foreach (TacticalBody body in _bodies.Values)
        {
            if (body == self || inShapeIds.Contains(body.Id))
            {
                continue;
            }

            if (shape.Foes && !IsHostile(actor, body))
            {
                continue;
            }

            BodyPlacement placement = PlacementOf(body);
            SpatialVec3 to = WorldPosOf(body);
            double horiz = Math.Sqrt(((to.X - from.X) * (to.X - from.X)) + ((to.Y - from.Y) * (to.Y - from.Y)));
            if (horiz <= shape.Range + placement.Radius && horiz < nearestDist)
            {
                if (shape.Sight && !SeesContinuous(self, body).Seen)
                {
                    continue;
                }

                nearestDist = horiz;
                nearestName = placement.Name;
            }
        }

        return nearestName;
    }

    /// <summary>Members of <paramref name="actor"/>'s own body that an ally-targeted action can affect.</summary>
    private List<Actor> EligibleAllies(Actor actor, TargetShape shape) =>
        ActorsOf(actor.Body)
            .Where(ally => ally.Member is not null && (!shape.Foes || !Down(ally)))
            .ToList();

    /// <summary>Picks the default ally target: the eligible member missing the most of the first track, else the actor itself or first eligible.</summary>
    private Actor? DefaultAlly(Actor actor, List<Actor> allies)
    {
        if (allies.Count == 0)
        {
            return null;
        }

        Definition? firstTrack = _context.Rules.Tracks.Values.FirstOrDefault();
        if (firstTrack is null)
        {
            return allies.FirstOrDefault(ally => ally.Id == actor.Id) ?? allies[0];
        }

        Evaluator evaluator = new(_context.Rules, null);
        Actor? mostMissing = null;
        decimal maxDeficit = 0;
        foreach (Actor ally in allies)
        {
            if (SelfOf(ally) is not Creature creature)
            {
                continue;
            }

            decimal max = evaluator.TrackMax(creature, firstTrack);
            decimal current = creature.Track(firstTrack.Id).Current ?? max;
            decimal deficit = max - current;
            if (deficit > maxDeficit)
            {
                maxDeficit = deficit;
                mostMissing = ally;
            }
        }

        return mostMissing ?? allies.FirstOrDefault(ally => ally.Id == actor.Id) ?? allies[0];
    }

    /// <summary>Display name for an aimed target stored on a running action (ally member name or target body name).</summary>
    internal string TargetLabel(Actor actor, TargetShape shape, string target)
    {
        if (shape.IsAlly)
        {
            return ActorsOf(actor.Body).FirstOrDefault(ally => ally.Id == target)?.Name ?? target;
        }

        return Body(target) is TacticalBody body ? PlacementOf(body).Name : target;
    }

    /// <summary>
    /// The body <paramref name="actor"/>'s <paramref name="action"/> aims at as it starts:
    /// <paramref name="at"/> (a body ID) when given, which it must reach and see, else the
    /// selection's. Returns why it can't otherwise.
    /// </summary>
    private (string? Target, string? Why) Aim(Actor actor, TimedAction action, string? at)
    {
        if (action.Target is not TargetShape shape)
        {
            return (null, at is null ? null : $"{action.Name} aims at nothing");
        }

        if (shape.IsAlly)
        {
            List<Actor> allies = EligibleAllies(actor, shape);
            if (at is null)
            {
                return DefaultAlly(actor, allies) is Actor chosen ? (chosen.Id, null) : (null, "no ally in reach");
            }

            List<Actor> allMembers = ActorsOf(actor.Body).Where(member => member.Member is not null).ToList();
            Actor? named;
            if (int.TryParse(at, out int number))
            {
                named = number >= 1 && number <= allMembers.Count ? allMembers[number - 1] : null;
            }
            else
            {
                named = allMembers.FirstOrDefault(member => member.Id.Equals(at, StringComparison.OrdinalIgnoreCase) || at.Equals(member.Local, StringComparison.OrdinalIgnoreCase));
                if (named is null)
                {
                    List<Actor> matches = allMembers.Where(member => member.Name.Equals(at, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (matches.Count > 1)
                    {
                        return (null, $"more than one ally is called '{at}'; use a character ID or party number");
                    }

                    named = matches.FirstOrDefault();
                }
            }
            if (named is null)
            {
                return (null, $"there is no ally called '{at}' in {PlacementOf(actor.Body).Name}");
            }

            return allies.Any(ally => ally.Id == named.Id) ? (named.Id, null) : (null, $"{named.Name} is down");
        }

        if (at is not null)
        {
            at = BodyNamed(at)?.Id ?? at;
        }

        List<Reach> aimable = Aimable(actor, shape, at);
        if (at is null)
        {
            if (Select(actor, action, aimable) is string chosen)
            {
                return (chosen, null);
            }

            if (!shape.RequireTarget)
            {
                return (null, null);
            }

            return ContinuousOutsideAimCone(actor, shape) is string outsideName
                ? (null, $"{outsideName} is outside aim cone (turn to face target)")
                : (null, "nothing in reach");
        }

        if (Body(at) is null)
        {
            return (null, $"there is no body '{at}' here");
        }

        if (aimable.Any(reach => reach.Body.Id == at))
        {
            return (at, null);
        }

        Reach? reached = Reaches(actor, shape, at).FirstOrDefault(reach => reach.Body.Id == at);
        TacticalBody targetBody = Body(at)!;
        string name = PlacementOf(targetBody).Name;
        if (reached is not null)
        {
            return (null, $"{name} can't be seen past {(reached.BlockedBy is Wall or Smoke ? $"the {reached.BlockedBy}" : PlacementOf(Body(reached.BlockedBy!)!).Name)}");
        }

        if (shape.Foes && !MayStrike(actor, targetBody, at))
        {
            return (null, $"{name} isn't a foe");
        }

        if (IsContinuous)
        {
            SpatialVec3 from = WorldPosOf(actor.Body);
            SpatialVec3 to = WorldPosOf(targetBody);
            double horiz = Math.Sqrt(((to.X - from.X) * (to.X - from.X)) + ((to.Y - from.Y) * (to.Y - from.Y)));
            if (horiz <= shape.Range + PlacementOf(targetBody).Radius)
            {
                return (null, $"{name} is outside aim cone (turn to face target)");
            }
        }

        return (null, $"{name} is out of reach");
    }

    /// <summary>
    /// The effect of an aimed action: it strikes the body it aimed at, or, if that is out of
    /// reach now, the one it would aim at instead. A travelling shot is loosed toward it; a
    /// hitscan shot or a blow strikes the first body that stops shots on the line there.
    /// </summary>
    private void Strike(Actor actor, TimedAction action, RunningAction running)
    {
        TargetShape shape = action.Target!;
        if (shape.IsAlly)
        {
            List<Actor> allies = EligibleAllies(actor, shape);
            Actor? targetAlly = allies.FirstOrDefault(ally => ally.Id == running.Target);
            if (targetAlly is null && LosesOrder(actor, running))
            {
                return;
            }

            targetAlly ??= DefaultAlly(actor, allies);
            if (targetAlly is null)
            {
                _context.Emit(new ActionMissedFact(Area.QualifiedId, actor.Body.Id, actor.Id, actor.Name, action.Id, action.Name, "no target", NowMs));
                return;
            }

            if (targetAlly.Id != running.Target)
            {
                _context.Emit(new ActionAimedFact(Area.QualifiedId, actor.Body.Id, actor.Id, actor.Name, action.Id, action.Name, targetAlly.Id, targetAlly.Name, NowMs));
            }

            HitActor(actor.Body, targetAlly, action.Definition, actor, null);
            return;
        }

        // A shot along the way its shooter faces aims at no one, unless an order named someone.
        bool free = IsContinuous && !shape.IsArea && (shape.IsCrosshair || shape.Pellets > 1 || !shape.RequireTarget);
        if (free && (_state.Moment is null || running.Target is null))
        {
            StrikeContinuousCrosshair(actor, action, running, shape);
            return;
        }

        // What lands at one moment of simultaneous turns reaches whoever it could as that moment began.
        List<Reach> aimable = _state.Moment?.Landing.GetValueOrDefault(TacticsRounds.KeyOf(actor)) ?? Aimable(actor, shape, running.Target);
        TacticalBody? target = aimable.FirstOrDefault(reach => reach.Body.Id == running.Target)?.Body;
        if (target is null && LosesOrder(actor, running))
        {
            return;
        }

        if (free)
        {
            StrikeContinuousCrosshair(actor, action, running, shape);
            return;
        }

        if (shape.IsArea)
        {
            if (aimable.Count == 0)
            {
                _context.Emit(new ActionMissedFact(Area.QualifiedId, actor.Body.Id, actor.Id, actor.Name, action.Id, action.Name, "no target", NowMs));
                return;
            }

            foreach (Reach reach in aimable.ToList())
            {
                if (Over || !_bodies.ContainsKey(reach.Body.Id))
                {
                    break;
                }

                HitArea(reach.Body, action.Definition, actor);
            }

            return;
        }

        if (target is null)
        {
            if (Select(actor, action, aimable) is not string chosen)
            {
                _context.Emit(new ActionMissedFact(Area.QualifiedId, actor.Body.Id, actor.Id, actor.Name, action.Id, action.Name, "no target", NowMs));
                return;
            }

            target = Body(chosen)!;
            _context.Emit(new ActionAimedFact(Area.QualifiedId, actor.Body.Id, actor.Id, actor.Name, action.Id, action.Name, target.Id, PlacementOf(target).Name, NowMs));
        }

        TacticalBody self = actor.Body;
        if (IsContinuous)
        {
            if (ResolveUnitsPerSec(action.Definition, actor, running, shape) is double ups)
            {
                LooseContinuous(action.Definition, actor, self, target, shape, ups);
                return;
            }

            if (shape.CellMs is int cMs)
            {
                LooseContinuous(action.Definition, actor, self, target, shape, 1000.0 / Math.Max(1, cMs));
                return;
            }

            if (!shape.Sight || SeesContinuous(self, target).Seen)
            {
                if (shape.Radius > 0)
                {
                    ApplySplashHit(CenterPointOf(target), shape.Radius, self.Id, action.Definition, actor, 0, shape.Foes, target.Id);
                }
                else
                {
                    Hit(target, action.Definition, actor, null, BlowFrom(actor, (self.X, self.Y)));
                }

                return;
            }

            _context.Emit(new ActionMissedFact(Area.QualifiedId, actor.Body.Id, actor.Id, actor.Name, action.Id, action.Name, "wall", NowMs));
            return;
        }

        if (shape.CellMs is int cellMs)
        {
            Loose(action.Definition, actor, target.Id, (self.X, self.Y), (target.X, target.Y), shape.RangeCells, cellMs);
            return;
        }

        (List<(int X, int Y)> cells, bool blocked) = Line(self.X, self.Y, target.X, target.Y);
        foreach ((int x, int y) in cells)
        {
            if (Struck(x, y, self.Id, target.Id) is TacticalBody struck)
            {
                Hit(struck, action.Definition, actor, null, BlowFrom(actor, (self.X, self.Y)));
                return;
            }
        }

        _context.Emit(new ActionMissedFact(Area.QualifiedId, actor.Body.Id, actor.Id, actor.Name, action.Id, action.Name, blocked ? "wall" : "no target", NowMs));
    }

    /// <summary>The body a shot entering (x, y) strikes: the one aimed at, if it stands there, else the first there that stops shots (not the shooter's).</summary>
    private TacticalBody? Struck(int x, int y, string? shooter, string? aimed)
    {
        List<TacticalBody> here = _bodies.Values.Where(body => (body.X, body.Y) == (x, y) && body.Id != shooter).ToList();
        return here.FirstOrDefault(body => body.Id == aimed) ?? here.FirstOrDefault(body => Stops(body, "shots"));
    }

    /// <summary>The <c>targets</c> command: the bodies <paramref name="action"/> reaches from <paramref name="actor"/> and the one it would aim at.</summary>
    public TargetsFact Targets(Actor actor, TimedAction action)
    {
        string? why = action.Target is null ? "it aims at nothing" : null;
        if (action.Target is TargetShape allyShape && allyShape.IsAlly)
        {
            why ??= OutOfReach(actor, allyShape);
            List<Actor> allies = EligibleAllies(actor, allyShape);
            string? chosenAlly = why is null ? DefaultAlly(actor, allies)?.Id : null;
            List<TargetsFact.Candidate> allyCandidates = allies
                .Select(ally => new TargetsFact.Candidate(ally.Id, ally.Name, actor.Body.X, actor.Body.Y, 0, 0, 0, true, null))
                .ToList();
            return new TargetsFact(Area.QualifiedId, actor.Body.Id, actor.Id, actor.Name, action.Id, action.Name, why, allyCandidates, chosenAlly);
        }

        List<Reach> reaches = action.Target is TargetShape shape ? Reaches(actor, shape) : [];
        why ??= OutOfReach(actor, action.Target!);

        string? chosen = why is null ? Select(actor, action, reaches.Where(reach => reach.Seen || !action.Target!.Sight).ToList()) : null;
        List<TargetsFact.Candidate> candidates = reaches
            .Select(reach => new TargetsFact.Candidate(reach.Body.Id, reach.Candidate.Name, reach.Body.X, reach.Body.Y, reach.Candidate.Ahead, reach.Candidate.Side, reach.Candidate.Distance, reach.Seen, reach.BlockedBy is string id and not (Wall or Smoke) ? PlacementOf(Body(id)!).Name : reach.BlockedBy))
            .ToList();
        return new TargetsFact(Area.QualifiedId, actor.Body.Id, actor.Id, actor.Name, action.Id, action.Name, why, candidates, chosen);
    }

    /// <summary>The <c>sight</c> command: whether <paramref name="from"/> sees <paramref name="to"/>.</summary>
    public SightFact Sight(TacticalBody from, TacticalBody to)
    {
        (bool seen, string? blockedBy) = Sees(from, to);
        string? blockerName = blockedBy is string id and not (Wall or Smoke) ? PlacementOf(Body(id)!).Name : null;
        return new SightFact(Area.QualifiedId, from.Id, PlacementOf(from).Name, to.Id, PlacementOf(to).Name, seen, blockedBy, blockerName);
    }
}
