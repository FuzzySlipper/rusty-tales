using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Sdk;

namespace RustyTales.Core.Combat;

/// <summary>
/// The boards of a turn-based fight facing each other in one space, and the blows cast through
/// them. Each side's board is centred on its own middle file with its leading line one step
/// out from the space's middle line; the first side faces north and every other side is turned
/// by its facing (<see cref="BoardFrame.Turn"/>), so the second faces it half a turn round and
/// one side's left is the other's right. A blow is the true line from the striker's place to
/// its target's (<see cref="BoardCast.Cast"/>, the cast a tactical formation uses).
/// </summary>
public sealed partial class CombatRunner
{
    /// <summary>Whether <paramref name="action"/> is a blow cast through the boards: it says cast, and this fight is on boards.</summary>
    private bool Casts(Definition action) =>
        BoardWidth(_combat) is not null && action.Json.TryGetProperty("cast", out System.Text.Json.JsonElement cast) && cast.GetBoolean();

    /// <summary>Which way side <paramref name="side"/>'s board faces: the first north, the next south, and so on.</summary>
    private static Facing FacingOf(int side) => side % 2 == 0 ? Facing.North : Facing.South;

    /// <summary>Where side <paramref name="side"/>'s board sits: its middle file and its leading line, in its own coordinates.</summary>
    private (decimal MiddleX, int FrontY) OriginOf(int side)
    {
        List<(int X, int Y)> spots = _sides[side].Members.Where(member => member.Board is not null).Select(member => member.Board!.Value).ToList();
        return spots.Count == 0 ? (0m, 0) : ((spots.Min(spot => spot.X) + spots.Max(spot => spot.X)) / 2m, spots.Min(spot => spot.Y));
    }

    /// <summary>The point <paramref name="local"/> on side <paramref name="side"/>'s board, in the fight's shared space.</summary>
    private BoardPoint SharedOf(int side, BoardPoint local)
    {
        (decimal middle, int front) = OriginOf(side);
        (decimal x, decimal y) = BoardFrame.Turn(local.X - middle, local.Y - front + 1, FacingOf(side));
        return new BoardPoint(x, y);
    }

    /// <summary>The shared-space point <paramref name="shared"/> in side <paramref name="side"/>'s board coordinates.</summary>
    private BoardPoint LocalOf(int side, BoardPoint shared)
    {
        (decimal middle, int front) = OriginOf(side);
        (decimal x, decimal y) = BoardFrame.Unturn(shared.X, shared.Y, FacingOf(side));
        return new BoardPoint(x + middle, y + front - 1);
    }

    private static BoardPoint PointOf(Combatant member) => new(member.Board!.Value.X, member.Board.Value.Y);

    /// <summary>
    /// The members of <paramref name="side"/> the line from <paramref name="from"/> (shared space)
    /// toward <paramref name="aim"/> (shared space) crosses on that side's board, in order.
    /// </summary>
    private List<Combatant> Crossed(int side, BoardPoint from, BoardPoint aim)
    {
        List<Combatant> placed = _sides[side].Members.Where(member => member.Board is not null).ToList();
        List<(int X, int Y)> spots = placed.Select(member => member.Board!.Value).ToList();
        return BoardCast.Cast(spots, LocalOf(side, from), LocalOf(side, aim))
            .Where(step => step.OnLine)
            .Select(step => placed[step.Index])
            .ToList();
    }

    /// <summary>
    /// Whether <paramref name="actor"/> can't cast a blow at <paramref name="target"/>: its line
    /// crosses a member of its own side still in the fight. Casting across the opposing boards
    /// applies only to enemies; ally and self targets on the actor's own side are never blocked.
    /// </summary>
    private bool BlockedByOwnSide(Combatant actor, Combatant target)
    {
        if (target.Side == actor.Side || actor.Board is null || target.Board is null)
        {
            return false;
        }

        BoardPoint from = SharedOf(actor.Side, PointOf(actor));
        BoardPoint aim = SharedOf(target.Side, PointOf(target));
        return Crossed(actor.Side, from, aim).Any(member => member != actor && !member.Defeated);
    }

    /// <summary>
    /// Whom a blow <paramref name="actor"/> casts at <paramref name="target"/> lands on: the first
    /// member of the target's side still in the fight that its line crosses, passing the fallen;
    /// the target when nobody stands in the way.
    /// </summary>
    private Combatant LandsOn(Combatant actor, Combatant target)
    {
        if (actor.Board is null || target.Board is null)
        {
            return target;
        }

        BoardPoint from = SharedOf(actor.Side, PointOf(actor));
        BoardPoint aim = SharedOf(target.Side, PointOf(target));
        return Crossed(target.Side, from, aim).FirstOrDefault(member => !member.Defeated) ?? target;
    }
}
