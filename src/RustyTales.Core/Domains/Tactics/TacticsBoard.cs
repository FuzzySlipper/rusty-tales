using RustyTales.Core.Campaigns;
using RustyTales.Kernel.Grids;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// Where a formation board stands in the world: its body's cell (<paramref name="X"/>,
/// <paramref name="Y"/>), the way the body faces, and how many board positions span one cell
/// (<paramref name="PerCell"/>; the board's pitch is 1 / PerCell of a cell).
/// <para>
/// Local coordinates: x runs to the group's right and y toward its rear, one unit per
/// position, and 0, 0 is the body's cell centre; facing north they run the world's way (x
/// east, y south). World points are in cells, a cell's centre at its own coordinates. Local
/// to world turns the local point by the body's facing, scales it by the pitch and adds the
/// cell; world to local undoes that. Nothing else converts between the two.
/// </para>
/// </summary>
public sealed record BoardFrame(int X, int Y, Facing Facing, int PerCell)
{
    /// <summary>Where the local point <paramref name="local"/> is in the world.</summary>
    public BoardPoint ToWorld(BoardPoint local)
    {
        (decimal x, decimal y) = Turn(local.X, local.Y, Facing);
        return new BoardPoint(Normal(X + x / PerCell), Normal(Y + y / PerCell));
    }

    /// <summary>Where the world point <paramref name="world"/> is on the board, in local coordinates.</summary>
    public BoardPoint ToLocal(BoardPoint world)
    {
        (decimal x, decimal y) = Unturn((world.X - X) * PerCell, (world.Y - Y) * PerCell, Facing);
        return new BoardPoint(Normal(Math.Round(x, 20)), Normal(Math.Round(y, 20)));
    }

    /// <summary>A local offset turned to face <paramref name="facing"/>: a quarter turn clockwise per step from north.</summary>
    public static (decimal X, decimal Y) Turn(decimal x, decimal y, Facing facing) => facing switch
    {
        Facing.East => (-y, x),
        Facing.South => (-x, -y),
        Facing.West => (y, -x),
        _ => (x, y),
    };

    /// <summary>The inverse of <see cref="Turn"/>.</summary>
    public static (decimal X, decimal Y) Unturn(decimal x, decimal y, Facing facing) => facing switch
    {
        Facing.East => (y, -x),
        Facing.South => (-x, -y),
        Facing.West => (-y, x),
        _ => (x, y),
    };

    /// <summary><paramref name="value"/> without trailing zeros, so 1.000 reads as 1.</summary>
    private static decimal Normal(decimal value) => value / 1.0000000000000000000000000000m;
}

/// <summary>
/// Casts through a formation board, in its local coordinates. One function chooses a blow's
/// line (<see cref="Cast"/>); reach's line forward is <see cref="Ahead"/>.
/// </summary>
public static class BoardCast
{
    /// <summary>The neighbouring cells a blow may come from, as local directions, clockwise from straight ahead (0, -1).</summary>
    public static IReadOnlyList<(int X, int Y)> Approaches { get; } = [(0, -1), (1, -1), (1, 0), (1, 1), (0, 1), (-1, 1), (-1, 0), (-1, -1)];

    /// <summary>How far the board reaches from its origin: the largest coordinate, either way.</summary>
    public static int Reach(IReadOnlyList<(int X, int Y)> positions) =>
        positions.Count == 0 ? 0 : positions.Max(position => Math.Max(Math.Abs(position.X), Math.Abs(position.Y)));

    /// <summary>The board position a local point falls in (positions are centred on whole coordinates).</summary>
    public static GridCell CellOf(BoardPoint point) =>
        new((int)Math.Floor(point.X + 0.5m), (int)Math.Floor(point.Y + 0.5m));

    /// <summary>
    /// The positions a blow from <paramref name="from"/> aimed at <paramref name="aim"/> reaches,
    /// in order, as indexes into <paramref name="positions"/>, each with whether its line crosses
    /// it. The line is the true line from the source point, kept exact however finely it falls
    /// between positions, through the aim and on until it leaves the board. It crosses every
    /// position whose square (a unit square centred on the position, edges included) it touches,
    /// in the order it reaches them: where it passes exactly through a corner, the positions
    /// beside the corner come before the one beyond it, the one it keeps its x for first, as
    /// <see cref="GridSearch.LineCells"/> steps a centre-to-centre line. The positions it does not
    /// cross follow, nearest the line first, then nearest the source, then by y and x. A blow
    /// from within the aim's own position comes in from straight ahead.
    /// </summary>
    public static IReadOnlyList<(int Index, bool OnLine)> Cast(IReadOnlyList<(int X, int Y)> positions, BoardPoint from, BoardPoint aim)
    {
        if (CellOf(from) == CellOf(aim))
        {
            from = new BoardPoint(aim.X, CellOf(aim).Y - Reach(positions) - 1);
        }

        decimal dx = aim.X - from.X;
        decimal dy = aim.Y - from.Y;
        List<(int Index, decimal Enter, bool Touch)> crossed = [];
        for (int i = 0; i < positions.Count; i++)
        {
            if (Crossing(positions[i], from, dx, dy) is (decimal enter, decimal exit))
            {
                crossed.Add((i, enter, enter == exit));
            }
        }

        List<(int, bool)> path = crossed
            .OrderBy(entry => entry.Enter)
            .ThenBy(entry => entry.Touch ? 0 : 1)
            .ThenBy(entry => Math.Sign(dx) * (positions[entry.Index].X - from.X))
            .ThenBy(entry => Math.Sign(dy) * (positions[entry.Index].Y - from.Y))
            .ThenBy(entry => positions[entry.Index].X)
            .ThenBy(entry => positions[entry.Index].Y)
            .Select(entry => (entry.Index, true))
            .ToList();
        HashSet<int> onLine = crossed.Select(entry => entry.Index).ToHashSet();
        IEnumerable<int> rest = Enumerable.Range(0, positions.Count)
            .Where(i => !onLine.Contains(i))
            .OrderBy(i => Math.Abs(dx * (positions[i].Y - from.Y) - dy * (positions[i].X - from.X)))
            .ThenBy(i => dx * (positions[i].X - from.X) + dy * (positions[i].Y - from.Y))
            .ThenBy(i => positions[i].Y)
            .ThenBy(i => positions[i].X);
        path.AddRange(rest.Select(i => (i, false)));
        return path;
    }

    /// <summary>
    /// Where the ray from <paramref name="from"/> along (<paramref name="dx"/>, <paramref name="dy"/>)
    /// is inside <paramref name="position"/>'s closed unit square, as distances along it (from 0):
    /// null when it misses, and equal when it only touches an edge or corner.
    /// </summary>
    private static (decimal Enter, decimal Exit)? Crossing((int X, int Y) position, BoardPoint from, decimal dx, decimal dy)
    {
        decimal enter = 0m;
        decimal exit = decimal.MaxValue;
        foreach ((decimal start, decimal step, int centre) in new[] { (from.X, dx, position.X), (from.Y, dy, position.Y) })
        {
            decimal low = centre - 0.5m;
            decimal high = centre + 0.5m;
            if (step == 0)
            {
                if (start < low || start > high)
                {
                    return null;
                }

                continue;
            }

            decimal near = ((step > 0 ? low : high) - start) / step;
            decimal far = ((step > 0 ? high : low) - start) / step;
            enter = Math.Max(enter, near);
            exit = Math.Min(exit, far);
        }

        return enter <= exit ? (enter, exit) : null;
    }

    /// <summary>The positions straight ahead of <paramref name="from"/> (toward lower y), nearest first: the line a member reaches out along.</summary>
    public static IReadOnlyList<int> Ahead(IReadOnlyList<(int X, int Y)> positions, (int X, int Y) from)
    {
        Dictionary<(int, int), int> index = positions.Select((position, i) => (position, i)).ToDictionary(entry => entry.position, entry => entry.i);
        GridCell start = new(from.X, from.Y);
        GridCell end = new(from.X, -(Reach(positions) + 1));
        if (end.Y >= start.Y)
        {
            return [];
        }

        return GridSearch.LineCells(start, end)
            .Where(cell => index.ContainsKey((cell.X, cell.Y)))
            .Select(cell => index[(cell.X, cell.Y)])
            .ToList();
    }
}
