using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;

using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// Shots in flight. A shot's path is laid when it is loosed (the spatial world's line,
/// up to its range or a wall); it enters one cell of it every cell_ms, and strikes the
/// body it was aimed at, or else the first body that stops shots, in a cell it enters.
/// Entries happen at their own milliseconds, in time order across shots (then by shot
/// ID), whatever the clock step's length.
/// </summary>
internal sealed partial class TacticalWorld
{
    /// <summary>
    /// Looses a shot from <paramref name="source"/> along the line from <paramref name="from"/>
    /// through <paramref name="toward"/>, out to <paramref name="range"/> cells and never short of
    /// <paramref name="toward"/> (a lane reaches farther to the side than its range ahead).
    /// </summary>
    public void Loose(Definition source, Actor? by, string? aimed, (int X, int Y) from, (int X, int Y) toward, int range, int cellMs)
    {
        (int dx, int dy) = (toward.X - from.X, toward.Y - from.Y);
        int span = Math.Max(Math.Abs(dx), Math.Abs(dy));
        range = Math.Max(range, span);
        int stretch = span == 0 ? 0 : (range + span - 1) / span;
        (int X, int Y) end = (from.X + dx * stretch, from.Y + dy * stretch);
        (List<(int X, int Y)> cells, bool blocked) = span == 0 ? ([], false) : Line(from.X, from.Y, end.X, end.Y);
        List<(int X, int Y)> path = cells.Where(cell => Math.Max(Math.Abs(cell.X - from.X), Math.Abs(cell.Y - from.Y)) <= range).ToList();
        bool walled = blocked && path.Count == cells.Count;
        Projectile shot = new()
        {
            Id = _state.NextProjectile++,
            Area = Area.QualifiedId,
            Body = by?.Body.Id,
            Actor = by?.Id,
            Source = source.QualifiedId,
            FromEvent = by is null,
            Aimed = aimed,
            FromX = from.X,
            FromY = from.Y,
            Path = path,
            Walled = walled,
            CellMs = cellMs,
            StartMs = NowMs,
            Charge = _state.ActiveActionCharge,
            HeldMs = _state.ActiveActionHeldMs,
        };
        (int toX, int toY) = path.Count == 0 ? from : path[^1];
        _context.Emit(new ProjectileMotionFact(Area.QualifiedId, shot.Id, shot.Body, shot.Actor, shot.Source, from.X, from.Y, toX, toY, cellMs, shot.StartMs, shot.EndMs - shot.StartMs));
        if (path.Count == 0)
        {
            _context.Emit(new ProjectileStoppedFact(Area.QualifiedId, shot.Id, from.X, from.Y, walled ? "wall" : "range", NowMs, shot.Source));
            return;
        }

        _state.Projectiles.Add(shot);
    }

    /// <summary>Looses a shot no one aimed (a trap) from <paramref name="from"/> toward <paramref name="direction"/>.</summary>
    public void Loose(Definition source, (int X, int Y) from, Facing direction, int range, int cellMs)
    {
        (int dx, int dy) = Facings.Step(direction);
        Loose(source, null, null, from, (from.X + dx, from.Y + dy), range, cellMs);
    }

    /// <summary>Moves this area's shots on to <paramref name="endMs"/>: each cell entry at its own millisecond, in time order, then by shot ID.</summary>
    public void Fly(long endMs)
    {
        while (!Over && NextEntry(endMs) is Projectile shot)
        {
            _state.NowMs = shot.EntryMs(shot.Next);
            Enter(shot);
        }

        if (!Over)
        {
            FlyContinuous(endMs);
        }

        _state.NowMs = endMs;
    }

    private Projectile? NextEntry(long endMs)
    {
        Projectile? next = null;
        foreach (Projectile shot in _state.Projectiles.Where(shot => !shot.Continuous && shot.Area == Area.QualifiedId))
        {
            long at = shot.EntryMs(shot.Next);
            if (at <= endMs && (next is null || at < next.EntryMs(next.Next) || (at == next.EntryMs(next.Next) && shot.Id < next.Id)))
            {
                next = shot;
            }
        }

        return next;
    }

    /// <summary><paramref name="shot"/> enters its next cell: it strikes a body there, or stops there if it is the last.</summary>
    private void Enter(Projectile shot)
    {
        (int x, int y) = shot.Path[shot.Next];
        shot.Next++;
        if (Struck(x, y, shot.Body, shot.Aimed) is TacticalBody struck)
        {
            _state.Projectiles.Remove(shot);
            Definition source = (Definition)_context.Definitions.Find(shot.FromEvent ? "event" : TacticsActionTypes.TimedAction.Name, shot.Source)!;
            Actor? by = shot.Body is string body && Body(body) is TacticalBody shooter
                ? ActorsOf(shooter).FirstOrDefault(actor => actor.Id == shot.Actor)
                : null;
            (int X, int Y) entered = shot.Next >= 2 ? shot.Path[shot.Next - 2] : (shot.FromX, shot.FromY);
            WithActionCharge(shot.Charge, shot.HeldMs, () => Hit(struck, source, by, shot.Id, BlowFrom(by, entered)));
            return;
        }

        if (shot.Next == shot.Path.Count)
        {
            _state.Projectiles.Remove(shot);
            _context.Emit(new ProjectileStoppedFact(Area.QualifiedId, shot.Id, x, y, shot.Walled ? "wall" : "range", NowMs, shot.Source));
        }
    }
}
