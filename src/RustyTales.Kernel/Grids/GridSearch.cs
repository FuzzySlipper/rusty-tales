namespace RustyTales.Kernel.Grids;

/// <summary>
/// Canonical pure-.NET pathfinding, line-of-sight, and reachability algorithms operating
/// over any <see cref="IGridTopology"/> (edge-wall dungeon maps, 2D tilemaps, and tactical battlefields).
/// </summary>
public static class GridSearch
{
    private static readonly (int Dx, int Dy)[] OrthogonalSteps = [(1, 0), (-1, 0), (0, 1), (0, -1)];
    private static readonly (int Dx, int Dy)[] DiagonalSteps = [(1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1)];

    /// <summary>Grid distance between <paramref name="a"/> and <paramref name="b"/>.</summary>
    public static int Distance(GridCell a, GridCell b, bool diagonal)
    {
        int dx = Math.Abs(a.X - b.X);
        int dy = Math.Abs(a.Y - b.Y);
        return diagonal ? Math.Max(dx, dy) : dx + dy;
    }

    /// <summary>Cells one step from <paramref name="cell"/> inside <paramref name="grid"/>, straight steps first.</summary>
    public static IEnumerable<GridCell> Neighbours(IGridTopology grid, GridCell cell)
    {
        (int Dx, int Dy)[] steps = grid.AllowsDiagonal ? DiagonalSteps : OrthogonalSteps;
        for (int i = 0; i < steps.Length; i++)
        {
            GridCell next = new(cell.X + steps[i].Dx, cell.Y + steps[i].Dy);
            if (grid.Contains(next))
            {
                yield return next;
            }
        }
    }

    /// <summary>
    /// Half-cell centre-to-centre line of sight over <paramref name="grid"/>.
    /// Checks both cell-based <see cref="CellTraits.BlocksSight"/> on intermediate cells
    /// and edge-based <see cref="IGridTopology.BlocksSightBetween"/> across crossed cell edges.
    /// Where the ray runs exactly between cells, it is blocked only if every covering cell blocks.
    /// </summary>
    public static bool CanSee(IGridTopology grid, GridCell from, GridCell to)
    {
        if (from == to)
        {
            return true;
        }

        int dx = to.X - from.X;
        int dy = to.Y - from.Y;
        int steps = Math.Max(Math.Abs(dx), Math.Abs(dy)) * 2;
        GridCell previous = from;

        for (int step = 1; step < steps; step++)
        {
            // Points along the line at half-cell spacing, in doubled coordinates so they stay whole.
            int numeratorX = from.X * steps * 2 + dx * step * 2 + steps;
            int numeratorY = from.Y * steps * 2 + dy * step * 2 + steps;
            int denominator = steps * 2;
            List<int> xs = Covering(numeratorX, denominator);
            List<int> ys = Covering(numeratorY, denominator);

            // Check edge-based sight blocking when crossing directly from one cell to an orthogonal neighbour.
            if (xs.Count == 2 && ys.Count == 1)
            {
                GridCell left = new(xs[0], ys[0]);
                GridCell right = new(xs[1], ys[0]);
                if (grid.Contains(left) && grid.Contains(right) && grid.BlocksSightBetween(left, right))
                {
                    return false;
                }
            }
            else if (ys.Count == 2 && xs.Count == 1)
            {
                GridCell top = new(xs[0], ys[0]);
                GridCell bottom = new(xs[0], ys[1]);
                if (grid.Contains(top) && grid.Contains(bottom) && grid.BlocksSightBetween(top, bottom))
                {
                    return false;
                }
            }
            else if (xs.Count == 2 && ys.Count == 2)
            {
                // Passing exactly through a 4-cell corner: blocked if both orthogonal edge paths
                // connecting the ray's entry and exit quadrants are blocked.
                GridCell a = new(xs[0], ys[0]);
                GridCell b = new(xs[1], ys[0]);
                GridCell c = new(xs[0], ys[1]);
                GridCell d = new(xs[1], ys[1]);
                bool mainDiagonal = (dx > 0 && dy > 0) || (dx < 0 && dy < 0);
                bool pathOneBlocked = mainDiagonal
                    ? !grid.Contains(a) || !grid.Contains(b) || grid.BlocksSightBetween(a, b)
                        || !grid.Contains(d) || grid.BlocksSightBetween(b, d)
                    : !grid.Contains(b) || !grid.Contains(a) || grid.BlocksSightBetween(b, a)
                        || !grid.Contains(c) || grid.BlocksSightBetween(a, c);
                bool pathTwoBlocked = mainDiagonal
                    ? !grid.Contains(a) || !grid.Contains(c) || grid.BlocksSightBetween(a, c)
                        || !grid.Contains(d) || grid.BlocksSightBetween(c, d)
                    : !grid.Contains(b) || !grid.Contains(d) || grid.BlocksSightBetween(b, d)
                        || !grid.Contains(c) || grid.BlocksSightBetween(d, c);
                if (pathOneBlocked && pathTwoBlocked)
                {
                    return false;
                }
            }

            List<GridCell> cells = [];
            for (int ix = 0; ix < xs.Count; ix++)
            {
                for (int iy = 0; iy < ys.Count; iy++)
                {
                    GridCell cell = new(xs[ix], ys[iy]);
                    if (cell != from && cell != to)
                    {
                        cells.Add(cell);
                    }
                }
            }

            if (cells.Count > 0 && cells.All(cell => !grid.Contains(cell) || grid.TraitsAt(cell).BlocksSight))
            {
                return false;
            }

            if (xs.Count == 1 && ys.Count == 1)
            {
                GridCell current = new(xs[0], ys[0]);
                if (current != previous && IsTransitionSightBlocked(grid, previous, current))
                {
                    return false;
                }

                previous = current;
            }
        }

        if (to != previous && IsTransitionSightBlocked(grid, previous, to))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// The cells a centre-to-centre line from <paramref name="from"/> to <paramref name="to"/>
    /// passes, in order, sampled at half-cell spacing as <see cref="CanSee"/> walks it: not
    /// <paramref name="from"/>, ending with <paramref name="to"/>. Where the line runs exactly
    /// between cells, both are listed, and where it passes through a corner, the cells beside it come before the cell beyond it.
    /// </summary>
    public static IReadOnlyList<GridCell> LineCells(GridCell from, GridCell to)
    {
        List<GridCell> cells = [];
        if (from == to)
        {
            return cells;
        }

        int dx = to.X - from.X;
        int dy = to.Y - from.Y;
        int steps = Math.Max(Math.Abs(dx), Math.Abs(dy)) * 2;
        for (int step = 1; step <= steps; step++)
        {
            // Cells the line touches at once are listed nearest the start first (the way it travels
            // along each axis), so the cell it runs on into comes last and cover is met in order.
            List<int> xs = Covering(from.X * steps * 2 + dx * step * 2 + steps, steps * 2);
            List<int> ys = Covering(from.Y * steps * 2 + dy * step * 2 + steps, steps * 2);
            if (dx < 0)
            {
                xs.Reverse();
            }

            if (dy < 0)
            {
                ys.Reverse();
            }

            foreach (int x in xs)
            {
                foreach (int y in ys)
                {
                    GridCell cell = new(x, y);
                    if (cell != from && !cells.Contains(cell))
                    {
                        cells.Add(cell);
                    }
                }
            }
        }

        return cells;
    }

    private static bool IsTransitionSightBlocked(IGridTopology grid, GridCell from, GridCell to)
    {
        if (!grid.Contains(from) || !grid.Contains(to))
        {
            return false;
        }

        int adx = Math.Abs(to.X - from.X);
        int ady = Math.Abs(to.Y - from.Y);
        if (adx + ady == 1)
        {
            return grid.BlocksSightBetween(from, to);
        }

        if (adx == 1 && ady == 1)
        {
            GridCell cornerA = new(to.X, from.Y);
            GridCell cornerB = new(from.X, to.Y);
            bool blockedA = !grid.Contains(cornerA) || grid.BlocksSightBetween(from, cornerA) || grid.BlocksSightBetween(cornerA, to);
            bool blockedB = !grid.Contains(cornerB) || grid.BlocksSightBetween(from, cornerB) || grid.BlocksSightBetween(cornerB, to);
            return blockedA && blockedB;
        }

        return false;
    }

    /// <summary>
    /// Forward Dijkstra from <paramref name="start"/> within <paramref name="budget"/> movement cost,
    /// returning the cheapest path to every reachable cell.
    /// </summary>
    public static Dictionary<GridCell, (int Cost, IReadOnlyList<GridCell> Path)> ReachableWithin(
        IGridTopology grid,
        GridCell start,
        int budget,
        IReadOnlySet<GridCell>? blocked = null)
    {
        Dictionary<GridCell, (int Cost, IReadOnlyList<GridCell> Path)> paths = new()
        {
            [start] = (0, []),
        };
        PriorityQueue<GridCell, int> frontier = new();
        frontier.Enqueue(start, 0);

        while (frontier.TryDequeue(out GridCell cell, out int cost))
        {
            if (paths[cell].Cost != cost)
            {
                continue;
            }

            foreach (GridCell next in Neighbours(grid, cell))
            {
                if (!grid.CanStep(cell, next) || (blocked is not null && blocked.Contains(next)))
                {
                    continue;
                }

                int stepCost = Math.Max(1, grid.TraitsAt(next).MoveCost);
                int total = cost + stepCost;
                if (total > budget || (paths.TryGetValue(next, out (int Cost, IReadOnlyList<GridCell> Path) known) && known.Cost <= total))
                {
                    continue;
                }

                List<GridCell> path = [.. paths[cell].Path, next];
                paths[next] = (total, path);
                frontier.Enqueue(next, total);
            }
        }

        return paths;
    }

    /// <summary>
    /// Reverse Dijkstra from <paramref name="goals"/> (cost 0 at every goal cell):
    /// returns the minimum movement cost required to reach any goal cell from each cell,
    /// where stepping from <c>neighbour</c> into <c>cell</c> pays <c>cell</c>'s move cost.
    /// </summary>
    public static Dictionary<GridCell, int> CostsToGoals(
        IGridTopology grid,
        IEnumerable<GridCell> goals,
        IReadOnlySet<GridCell>? blocked = null)
    {
        Dictionary<GridCell, int> costs = [];
        PriorityQueue<GridCell, int> frontier = new();

        foreach (GridCell goal in goals)
        {
            if (costs.TryAdd(goal, 0))
            {
                frontier.Enqueue(goal, 0);
            }
        }

        while (frontier.TryDequeue(out GridCell cell, out int cost))
        {
            if (cost > costs[cell])
            {
                continue;
            }

            int enterCellCost = Math.Max(1, grid.TraitsAt(cell).MoveCost);
            foreach (GridCell neighbour in Neighbours(grid, cell))
            {
                if (!grid.TraitsAt(neighbour).Passable
                    || (blocked is not null && blocked.Contains(neighbour))
                    || !grid.CanStep(neighbour, cell))
                {
                    continue;
                }

                int through = cost + enterCellCost;
                if (!costs.TryGetValue(neighbour, out int known) || through < known)
                {
                    costs[neighbour] = through;
                    frontier.Enqueue(neighbour, through);
                }
            }
        }

        return costs;
    }

    /// <summary>
    /// Forward A* from <paramref name="start"/> toward the nearest cell in <paramref name="goals"/>,
    /// returning the immediate next step from <paramref name="start"/>. Bounded by <paramref name="maxExpansions"/>
    /// so pathfinding on large continuous worlds stays fast; if the cap is reached on a long cross-world path,
    /// returns the first step toward the closest frontier cell discovered.
    /// </summary>
    public static GridCell? FirstStepToward(
        IGridTopology grid,
        GridCell start,
        IReadOnlyList<GridCell> goals,
        IReadOnlySet<GridCell>? blocked = null,
        int maxExpansions = 4096)
    {
        if (!grid.Contains(start) || goals.Count == 0)
        {
            return null;
        }

        HashSet<GridCell> goalSet = [];
        for (int i = 0; i < goals.Count; i++)
        {
            GridCell goal = goals[i];
            if (goal == start)
            {
                return null;
            }

            if (grid.Contains(goal) && (blocked is null || !blocked.Contains(goal)))
            {
                goalSet.Add(goal);
            }
        }

        if (goalSet.Count == 0)
        {
            return null;
        }

        bool diagonal = grid.AllowsDiagonal;
        int Heuristic(GridCell cell)
        {
            int best = int.MaxValue;
            foreach (GridCell goal in goalSet)
            {
                int d = Distance(cell, goal, diagonal);
                if (d < best)
                {
                    best = d;
                }
            }

            return best;
        }

        int startH = Heuristic(start);
        Dictionary<GridCell, int> gScore = new() { [start] = 0 };
        Dictionary<GridCell, GridCell> firstStep = [];
        PriorityQueue<GridCell, (int F, int H, int Order)> open = new();
        int order = 0;
        open.Enqueue(start, (startH, startH, order++));

        int expansions = 0;
        GridCell? bestFrontierStep = null;
        int bestFrontierH = startH;

        while (open.TryDequeue(out GridCell current, out _))
        {
            int currentG = gScore[current];
            if (goalSet.Contains(current))
            {
                return firstStep.TryGetValue(current, out GridCell step) ? step : null;
            }

            if (current != start && firstStep.TryGetValue(current, out GridCell currentFirst))
            {
                int h = Heuristic(current);
                if (h < bestFrontierH)
                {
                    bestFrontierH = h;
                    bestFrontierStep = currentFirst;
                }
            }

            if (expansions++ >= maxExpansions)
            {
                return bestFrontierStep;
            }

            foreach (GridCell next in Neighbours(grid, current))
            {
                if ((blocked is not null && blocked.Contains(next))
                    || !grid.TraitsAt(next).Passable
                    || !grid.CanStep(current, next))
                {
                    continue;
                }

                int stepCost = Math.Max(1, grid.TraitsAt(next).MoveCost);
                int tentativeG = currentG + stepCost;
                if (gScore.TryGetValue(next, out int knownG) && tentativeG >= knownG)
                {
                    continue;
                }

                gScore[next] = tentativeG;
                firstStep[next] = current == start ? next : firstStep[current];
                int h = Heuristic(next);
                open.Enqueue(next, (tentativeG + h, h, order++));
            }
        }

        return null;
    }

    /// <summary>BFS flood fill of all cells reachable from <paramref name="start"/>.</summary>
    public static HashSet<GridCell> FloodFill(
        IGridTopology grid,
        GridCell start,
        IReadOnlySet<GridCell>? blocked = null)
    {
        HashSet<GridCell> visited = [];
        if (!grid.Contains(start))
        {
            return visited;
        }

        Queue<GridCell> queue = new();
        visited.Add(start);
        queue.Enqueue(start);

        while (queue.Count > 0)
        {
            GridCell cell = queue.Dequeue();
            foreach (GridCell next in Neighbours(grid, cell))
            {
                if (visited.Contains(next) || !grid.CanStep(cell, next) || (blocked is not null && blocked.Contains(next)))
                {
                    continue;
                }

                visited.Add(next);
                queue.Enqueue(next);
            }
        }

        return visited;
    }

    private static List<int> Covering(int numerator, int denominator)
    {
        int index = (int)Math.Floor((double)numerator / denominator);
        return numerator % denominator == 0 ? [index - 1, index] : [index];
    }
}
