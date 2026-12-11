using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;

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
                return $"{actor.Name} is busy: {ActionNamed(busy.Action).Name} {busy.PhaseName} until {busy.PhaseEndMs} ms.";
            }
        }

        formation.State.Change = new FormationChange(change.Id, NowMs, moves);
        formation.State.Draft = null;
        _context.Emit(new FormationChangeFact(formation.Shape.Id, formation.Shape.Name, "started", moves, NowMs));
        foreach (Actor actor in movers)
        {
            if (StartAction(actor, change) is string why && formation.State.Change is FormationChange started)
            {
                formation.State.Change = null;
                _context.Emit(new FormationChangeFact(formation.Shape.Id, formation.Shape.Name, "cancelled", started.Moves, NowMs));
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
            _context.Emit(new FormationChangeFact(formation.Shape.Id, formation.Shape.Name, "cancelled", change.Moves, NowMs));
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
            _context.Emit(new FormationChangeFact(formation.Shape.Id, formation.Shape.Name, "done", change.Moves, NowMs));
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
        _context.Emit(new FormationChangeFact(formation.Shape.Id, formation.Shape.Name, "cancelled", change.Moves, NowMs));
    }

    /// <summary>
    /// The party member a hit on <paramref name="party"/> coming from (<paramref name="fromX"/>,
    /// <paramref name="fromY"/>) strikes: whoever screens that approach in the campaign's
    /// formation (asking tactics.screen), else, the approach exposed, the standing member
    /// nearest that side. Without a formation, the first standing member.
    /// </summary>
    internal Character? StruckMember(TacticalBody party, int fromX, int fromY)
    {
        if (PartyFormation.Of(_context) is not PartyFormation formation)
        {
            return ActorsOf(party).Select(actor => actor.Member).FirstOrDefault(member => member is { Durable.Defeated: false });
        }

        (int aheadX, int aheadY) = Facings.Step(party.Facing);
        (int rightX, int rightY) = (-aheadY, aheadX);
        (int dx, int dy) = (fromX - party.X, fromY - party.Y);
        int ahead = dx * aheadX + dy * aheadY;
        int side = dx * rightX + dy * rightY;
        (string sector, string lane) = Math.Abs(ahead) >= Math.Abs(side)
            ? (ahead >= 0 ? "front" : "rear", side < 0 ? "left" : side > 0 ? "right" : "center")
            : (side > 0 ? "right" : "left", ahead > 0 ? "front" : ahead < 0 ? "rear" : "center");
        return formation.Struck(_context, sector, lane);
    }
}
