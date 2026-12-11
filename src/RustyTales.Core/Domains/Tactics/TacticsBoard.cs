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
    /// it. The line runs from the position the source falls in, through the one the aim falls in,
    /// and on until it leaves the board, crossing positions as <see cref="GridSearch.LineCells"/>
    /// steps a line (where it runs exactly between two, both, the nearer the source first). The
    /// positions it does not cross follow, nearest the line first, then nearest the source, then
    /// by y and x. A blow from the aim's own position comes in from straight ahead.
    /// </summary>
    public static IReadOnlyList<(int Index, bool OnLine)> Cast(IReadOnlyList<(int X, int Y)> positions, BoardPoint from, BoardPoint aim)
    {
        int reach = Reach(positions);
        GridCell target = CellOf(aim);
        GridCell source = CellOf(from);
        if (source == target)
        {
            source = new GridCell(target.X, -(reach + 1));
            if (source == target)
            {
                source = new GridCell(target.X, target.Y - 1);
            }
        }

        int dx = target.X - source.X;
        int dy = target.Y - source.Y;
        GridCell end = target;
        while (Math.Max(Math.Abs(end.X), Math.Abs(end.Y)) <= reach)
        {
            end = new GridCell(end.X + dx, end.Y + dy);
        }

        Dictionary<(int, int), int> index = positions.Select((position, i) => (position, i)).ToDictionary(entry => entry.position, entry => entry.i);
        List<(int, bool)> path = [];
        HashSet<int> crossed = [];
        foreach (GridCell cell in GridSearch.LineCells(source, end))
        {
            if (index.TryGetValue((cell.X, cell.Y), out int i) && crossed.Add(i))
            {
                path.Add((i, true));
            }
        }

        IEnumerable<int> rest = Enumerable.Range(0, positions.Count)
            .Where(i => !crossed.Contains(i))
            .OrderBy(i => Math.Abs(dx * (positions[i].Y - source.Y) - dy * (positions[i].X - source.X)))
            .ThenBy(i => dx * (positions[i].X - source.X) + dy * (positions[i].Y - source.Y))
            .ThenBy(i => positions[i].Y)
            .ThenBy(i => positions[i].X);
        path.AddRange(rest.Select(i => (i, false)));
        return path;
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
