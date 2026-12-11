using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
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
    /// Which rank of its body an actor stands in: 0 is the front. A party member stands in
    /// the front rank when it is among the campaign's first front_row_size members (all of
    /// them without it); any other body is its own front rank. This is the seam party
    /// formations (11558) replace.
    /// </summary>
    internal int RankOf(Actor actor)
    {
        if (actor.Member is not Character member)
        {
            return 0;
        }

        int front = Campaign.Campaign.Json.TryGetProperty("front_row_size", out System.Text.Json.JsonElement size) ? size.GetInt32() : Campaign.Party.Count;
        return Campaign.Party.IndexOf(member) < front ? 0 : 1;
    }

    /// <summary>
    /// The party member a hit on the party body strikes: the first standing member of the
    /// front rank, else the first standing member. This is the seam formation screening
    /// (11558) replaces.
    /// </summary>
    internal Character? StruckMember(TacticalBody party)
    {
        List<Actor> actors = ActorsOf(party).Where(actor => actor.Member is { Durable.Defeated: false }).ToList();
        return (actors.FirstOrDefault(actor => RankOf(actor) == 0) ?? actors.FirstOrDefault())?.Member;
    }

    /// <summary>Whether <paramref name="body"/> stops <paramref name="what"/> (sight or shots) crossing its cell.</summary>
    private bool Stops(TacticalBody body, string what) =>
        !PlacementOf(body).Body.Json.TryGetProperty("blocks", out System.Text.Json.JsonElement blocks)
        || blocks.EnumerateArray().Any(entry => entry.GetString() == what);

    /// <summary>The cells the spatial world's line from (x, y) toward (toX, toY) crosses, and whether something that blocks sight stopped it.</summary>
    private (List<(int X, int Y)> Cells, bool Blocked) Line(int x, int y, int toX, int toY)
    {
        SightLine line = _context.Runner.World.Trace(new WorldPoint(Area.QualifiedId, x, y), new WorldPoint(Area.QualifiedId, toX, toY));
        return (line.Points.Select(point => ((int)point.X, (int)point.Y)).ToList(), line.Blocked);
    }

    /// <summary>
    /// Whether <paramref name="from"/> sees <paramref name="to"/>: the line between their cells
    /// reaches it, and no other body that stops sight stands on the way. What is in the way
    /// otherwise: a body's ID, or <c>wall</c>.
    /// </summary>
    internal (bool Seen, string? BlockedBy) Sees(TacticalBody from, TacticalBody to)
    {
        if ((from.X, from.Y) == (to.X, to.Y))
        {
            return (true, null);
        }

        (List<(int X, int Y)> cells, bool blocked) = Line(from.X, from.Y, to.X, to.Y);
        foreach ((int x, int y) in cells)
        {
            if ((x, y) == (to.X, to.Y))
            {
                return (true, null);
            }

            if (_bodies.Values.FirstOrDefault(body => body != from && body != to && (body.X, body.Y) == (x, y) && Stops(body, "sight")) is TacticalBody screen)
            {
                return (false, screen.Id);
            }
        }

        return blocked ? (false, "wall") : (true, null);
    }

    /// <summary>The bodies <paramref name="shape"/> reaches from <paramref name="actor"/>'s body, nearest first (then nearest straight ahead, then by ID).</summary>
    internal List<Reach> Reaches(Actor actor, TargetShape shape)
    {
        TacticalBody self = actor.Body;
        (int aheadX, int aheadY) = Facings.Step(self.Facing);
        (int rightX, int rightY) = Facings.Step(Facings.Turn(self.Facing, 1));
        string faction = PlacementOf(self).Faction;
        List<Reach> reaches = [];
        foreach (TacticalBody body in _bodies.Values.Where(body => body != self))
        {
            BodyPlacement placement = PlacementOf(body);
            if (shape.Foes && placement.Faction == faction)
            {
                continue;
            }

            (int dx, int dy) = (body.X - self.X, body.Y - self.Y);
            int ahead = dx * aheadX + dy * aheadY;
            int side = dx * rightX + dy * rightY;
            if (!shape.Reaches(ahead, side))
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
    private List<Reach> Aimable(Actor actor, TargetShape shape) =>
        Reaches(actor, shape).Where(reach => reach.Seen || !shape.Sight).ToList();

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
            RankOf(actor),
            action.Id,
            Facings.Name(actor.Body.Facing),
            NowMs,
            aimable.Select(reach => reach.Candidate).ToList(),
            byData);
        string? chosen = _context.Rules.Domains.Ask(TacticsHooks.SelectTarget, _context, query)?.Body;
        return chosen is null || aimable.Any(reach => reach.Body.Id == chosen) ? chosen : byData;
    }

    /// <summary>Why <paramref name="actor"/> can't aim <paramref name="action"/> at all now, or null.</summary>
    private string? CantAim(Actor actor, TimedAction action)
    {
        if (action.Target is not TargetShape shape)
        {
            return null;
        }

        if (shape.Ranks is int ranks && RankOf(actor) >= ranks)
        {
            return ranks == 1 ? "it reaches only from the front rank" : $"it reaches only from the first {ranks} ranks";
        }

        return Aimable(actor, shape).Count == 0 ? "nothing in reach" : null;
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

        List<Reach> aimable = Aimable(actor, shape);
        if (at is null)
        {
            return Select(actor, action, aimable) is string chosen ? (chosen, null) : (null, "nothing in reach");
        }

        if (Body(at) is null)
        {
            return (null, $"there is no body '{at}' here");
        }

        if (aimable.Any(reach => reach.Body.Id == at))
        {
            return (at, null);
        }

        Reach? reached = Reaches(actor, shape).FirstOrDefault(reach => reach.Body.Id == at);
        string name = PlacementOf(Body(at)!).Name;
        return (null, reached is null
            ? (shape.Foes && PlacementOf(Body(at)!).Faction == PlacementOf(actor.Body).Faction ? $"{name} isn't a foe" : $"{name} is out of reach")
            : $"{name} can't be seen past {(reached.BlockedBy == "wall" ? "the wall" : PlacementOf(Body(reached.BlockedBy!)!).Name)}");
    }

    /// <summary>
    /// The effect of an aimed action: it strikes the body it aimed at, or, if that is out of
    /// reach now, the one it would aim at instead. A travelling shot is loosed toward it; a
    /// hitscan shot or a blow strikes the first body that stops shots on the line there.
    /// </summary>
    private void Strike(Actor actor, TimedAction action, RunningAction running)
    {
        TargetShape shape = action.Target!;
        List<Reach> aimable = Aimable(actor, shape);
        TacticalBody? target = aimable.FirstOrDefault(reach => reach.Body.Id == running.Target)?.Body;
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
        if (shape.CellMs is int cellMs)
        {
            Loose(action.Definition, actor, target.Id, (self.X, self.Y), (target.X, target.Y), shape.Range, cellMs);
            return;
        }

        (List<(int X, int Y)> cells, bool blocked) = Line(self.X, self.Y, target.X, target.Y);
        foreach ((int x, int y) in cells)
        {
            if (Struck(x, y, self.Id, target.Id) is TacticalBody struck)
            {
                Hit(struck, action.Definition, actor, null);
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

    /// <summary>
    /// <paramref name="struck"/> is hit by <paramref name="source"/> (a timed action or a
    /// projectile event): its hit operations run on the party member struck, then its
    /// on_hit event, with <see cref="TacticsTargeting.Struck"/> naming the body struck.
    /// </summary>
    private void Hit(TacticalBody struck, Definition source, Actor? by, long? projectile)
    {
        BodyPlacement placement = PlacementOf(struck);
        Character? member = placement.Party ? StruckMember(struck) : null;
        _context.Emit(new BodyHitFact(Area.QualifiedId, struck.Id, placement.Name, member?.Name, by?.Body.Id, by?.Id, by?.Name, source.QualifiedId, projectile, struck.X, struck.Y, NowMs));
        if (member is not null && source.Json.TryGetProperty("hit", out _))
        {
            _context.RunOperations(source, "$.hit", member, null);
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

    /// <summary>The <c>targets</c> command: the bodies <paramref name="action"/> reaches from <paramref name="actor"/> and the one it would aim at.</summary>
    public TargetsFact Targets(Actor actor, TimedAction action)
    {
        string? why = action.Target is null ? "it aims at nothing" : null;
        List<Reach> reaches = action.Target is TargetShape shape ? Reaches(actor, shape) : [];
        if (why is null && action.Target!.Ranks is int ranks && RankOf(actor) >= ranks)
        {
            why = ranks == 1 ? "it reaches only from the front rank" : $"it reaches only from the first {ranks} ranks";
        }

        string? chosen = why is null ? Select(actor, action, reaches.Where(reach => reach.Seen || !action.Target!.Sight).ToList()) : null;
        List<TargetsFact.Candidate> candidates = reaches
            .Select(reach => new TargetsFact.Candidate(reach.Body.Id, reach.Candidate.Name, reach.Body.X, reach.Body.Y, reach.Candidate.Ahead, reach.Candidate.Side, reach.Candidate.Distance, reach.Seen, reach.BlockedBy is string id && id != "wall" ? PlacementOf(Body(id)!).Name : reach.BlockedBy))
            .ToList();
        return new TargetsFact(Area.QualifiedId, actor.Body.Id, actor.Id, actor.Name, action.Id, action.Name, why, candidates, chosen);
    }

    /// <summary>The <c>sight</c> command: whether <paramref name="from"/> sees <paramref name="to"/>.</summary>
    public SightFact Sight(TacticalBody from, TacticalBody to)
    {
        (bool seen, string? blockedBy) = Sees(from, to);
        string? blockerName = blockedBy is string id && id != "wall" ? PlacementOf(Body(id)!).Name : null;
        return new SightFact(Area.QualifiedId, from.Id, PlacementOf(from).Name, to.Id, PlacementOf(to).Name, seen, blockedBy, blockerName);
    }
}
