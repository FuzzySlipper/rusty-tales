using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// Re-forming the party in a tactical area: each moving member runs the
/// formation's change action on its own timeline, and the new positions hold
/// at once when the last mover reaches its effect phase. A mover's change cut
/// short cancels the whole re-forming; nobody moves.
/// </summary>
internal sealed partial class TacticalWorld
{
    /// <summary>Starts re-forming the party into <paramref name="moves"/>: every mover's change action, or none when one can't start. Returns why, or null.</summary>
    public string? StartFormationChange(PartyFormation formation, IReadOnlyList<FormationMove> moves)
    {
        if (Setup.Party is not BodyPlacement placement || Body(placement.Id) is not TacticalBody body)
        {
            return "the party isn't in this area.";
        }

        TimedAction change = TimedAction.Read(_context.Definitions, formation.Shape.Change!);
        List<Actor> movers = ActorsOf(body).Where(actor => moves.Any(move => move.Member == actor.Id)).ToList();
        foreach (Actor actor in movers)
        {
            ActorState state = body.Actors.GetValueOrDefault(actor.Id) ?? new ActorState();
            if (Unready(actor, state, change, out _, out _) is string why)
            {
                return $"{actor.Name} can't {change.Name}: {why}.";
            }

            if (state.Action is RunningAction busy && !MayCutShort(actor, busy, ActionNamed(busy.Action), change))
            {
                return busy.PhaseEndMs == long.MaxValue
                    ? $"{actor.Name} is holding {ActionNamed(busy.Action).Name} {busy.PhaseName} (use 'release' to execute)."
                    : $"{actor.Name} is busy: {ActionNamed(busy.Action).Name} {busy.PhaseName} until {busy.PhaseEndMs} ms.";
            }
        }

        formation.State.Change = new FormationChange(change.Id, NowMs, moves);
        formation.State.Draft = null;
        _context.Emit(new FormationChangeFact(formation.Shape.Id, formation.Shape.Name, "started", moves, NowMs));
        foreach (Actor actor in movers)
        {
            if (StartAction(actor, change) is string why)
            {
                if (formation.State.Change is FormationChange started)
                {
                    formation.State.Change = null;
                    _context.Emit(new FormationChangeFact(formation.Shape.Id, formation.Shape.Name, "cancelled", formation.DescribeMoves(started.Moves), NowMs));
                }

                CancelFormationMovers(body, change.Id, change, moves);
                return why;
            }
        }

        return null;
    }

    /// <summary>Drops a re-forming none of whose movers still runs the change action here (the party left the area).</summary>
    public void SettleFormation(PartyFormation formation)
    {
        if (formation.State.Change is not FormationChange change || Setup.Party is not BodyPlacement placement || Body(placement.Id) is not TacticalBody body)
        {
            return;
        }

        bool running = change.Moves.Any(move => body.Actors.GetValueOrDefault(move.Member)?.Action?.Action == change.Action);
        if (!running && change.Arrived.Count < change.Moves.Count)
        {
            formation.State.Change = null;
            _context.Emit(new FormationChangeFact(formation.Shape.Id, formation.Shape.Name, "cancelled", formation.DescribeMoves(change.Moves), NowMs));
        }
    }

    /// <summary><paramref name="actor"/>'s <paramref name="action"/> reached its effect: if it is a mover's change, it is in place, and the last one in commits the new formation.</summary>
    private void FormationEffect(Actor actor, TimedAction action)
    {
        if (actor.Member is null || PartyFormation.Of(_context) is not PartyFormation formation || formation.State.Change is not FormationChange change
            || change.Action != action.Id || !change.Moves.Any(move => move.Member == actor.Id))
        {
            return;
        }

        change.Arrived.Add(actor.Id);
        if (change.Arrived.Count == change.Moves.Count)
        {
            formation.Apply(change.Moves);
            formation.State.Change = null;
            _context.Emit(new FormationChangeFact(formation.Shape.Id, formation.Shape.Name, "done", formation.DescribeMoves(change.Moves), NowMs));
        }
    }

    /// <summary><paramref name="actor"/>'s <paramref name="action"/> was cut short: if it is a mover's change before its effect, the re-forming is off.</summary>
    private void FormationCutShort(Actor actor, TimedAction action)
    {
        if (actor.Member is null || PartyFormation.Of(_context) is not PartyFormation formation || formation.State.Change is not FormationChange change
            || change.Action != action.Id || change.Arrived.Contains(actor.Id) || !change.Moves.Any(move => move.Member == actor.Id))
        {
            return;
        }

        formation.State.Change = null;
        _context.Emit(new FormationChangeFact(formation.Shape.Id, formation.Shape.Name, "cancelled", formation.DescribeMoves(change.Moves), NowMs));
        CancelFormationMovers(actor.Body, change.Action, action, change.Moves);
    }

    private void CancelFormationMovers(TacticalBody body, string changeActionId, TimedAction action, IReadOnlyList<FormationMove> moves)
    {
        foreach (Actor mover in ActorsOf(body))
        {
            if (moves.Any(move => move.Member == mover.Id)
                && body.Actors.TryGetValue(mover.Id, out ActorState? state)
                && state.Action is RunningAction running
                && running.Action == changeActionId)
            {
                CutShort(mover, state, action, "order", null);
            }
        }
    }

    /// <summary>
    /// The board a monster group stands on: the formation its placement names, with who holds
    /// each position (by x,y) as its actor ID and whether they can be struck (still standing,
    /// and the formation's strikeable read over the member's own creature). Null for the party
    /// body, whose board is the campaign's (<see cref="PartyFormation"/>), and for a body whose
    /// placement names none.
    /// </summary>
    internal (FormationShape Shape, Dictionary<string, (string Member, bool Strikeable)> Holders)? GroupBoard(TacticalBody body)
    {
        BodyPlacement placement = PlacementOf(body);
        if (placement.Party || placement.Formation is not IDefinition formation)
        {
            return null;
        }

        FormationShape shape = FormationShape.Read(_context.Definitions, formation);
        Dictionary<string, (string Member, bool Strikeable)> holders = new(StringComparer.Ordinal);
        foreach (Actor actor in ActorsOf(body))
        {
            if (body.Places.TryGetValue(actor.Id, out string? position))
            {
                holders[position] = (actor.Id, !Down(actor) && SelfOf(actor) is Creature self && FormationCast.Strikeable(_context.Rules, shape, self));
            }
        }

        return (shape, holders);
    }

    /// <summary>
    /// Where a blow comes from, as a world point: the cell <paramref name="cell"/> it came out
    /// of (the striking body's, or the one a shot entered from), and when that is the striking
    /// body's own cell, <paramref name="by"/>'s own point on its body's formation board. This
    /// is the one place that chooses a blow's source; the line from it is
    /// <see cref="BoardCast.Cast"/>.
    /// </summary>
    internal BoardPoint BlowFrom(Actor? by, (int X, int Y) cell)
    {
        if (by is null || (by.Body.X, by.Body.Y) != cell)
        {
            return new BoardPoint(cell.X, cell.Y);
        }

        if (PlacementOf(by.Body).Party && PartyFormation.Of(_context) is PartyFormation formation)
        {
            return formation.Shape.Frame(cell.X, cell.Y, by.Body.Facing).ToWorld(PositionOf(by));
        }

        if (GroupBoard(by.Body) is (FormationShape shape, _))
        {
            return shape.Frame(cell.X, cell.Y, by.Body.Facing).ToWorld(PositionOf(by));
        }

        return new BoardPoint(cell.X, cell.Y);
    }

    /// <summary>
    /// The member a hit on <paramref name="body"/> coming from the world point
    /// <paramref name="from"/> strikes (<see cref="BlowFrom"/>): the blow's cast through the body's formation board, standing in its
    /// cell and facing its way (asking tactics.screen); the party's board is the campaign's
    /// formation, a monster group's its placement's. Without a board, the first member
    /// standing, in the order the body lists them; none for a body that acts as itself.
    /// </summary>
    internal Actor? StruckMember(TacticalBody body, BoardPoint from)
    {
        IReadOnlyList<Actor> actors = ActorsOf(body);
        if (PlacementOf(body).Party && PartyFormation.Of(_context) is PartyFormation formation)
        {
            Character? struck = formation.Struck(_context, formation.Shape.Frame(body.X, body.Y, body.Facing), body.Id, from);
            return struck is null ? null : actors.FirstOrDefault(actor => actor.Member == struck);
        }

        if (GroupBoard(body) is (FormationShape shape, Dictionary<string, (string Member, bool Strikeable)> holders))
        {
            BoardFrame frame = shape.Frame(body.X, body.Y, body.Facing);
            string? id = FormationCast.Struck(_context, FormationCast.Query(shape, frame, body.Id, holders, frame.ToLocal(from)));
            return id is null ? null : actors.FirstOrDefault(actor => actor.Id == id);
        }

        return actors.FirstOrDefault(actor => (actor.Member is not null || actor.Fighter is not null) && !Down(actor));
    }
}
