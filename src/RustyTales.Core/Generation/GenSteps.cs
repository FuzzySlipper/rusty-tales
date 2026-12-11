using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Generation;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Generation;

/// <summary>
/// The steps a generator layer can run (<c>tales schema gen-steps</c>). Each
/// reads its fields from the <see cref="LayerRun"/>, draws only from the
/// layer's scope and changes only the canvas. Adding a step is its shape in
/// <see cref="GenerationTypes"/>, a method here (or in its own part, such as
/// <c>GenSteps.Wfc.cs</c>) and a case in <see cref="Run"/>.
/// </summary>
public static partial class GenSteps
{
    public static void Run(string step, LayerRun run)
    {
        switch (step)
        {
            case "fill":
                Fill(run);
                break;
            case "noise":
                Noise(run);
                break;
            case "cellular":
                Cellular(run);
                break;
            case "regions":
                Regions(run);
                break;
            case "rooms":
                Rooms(run);
                break;
            case "connect":
                Connect(run);
                break;
            case "stamp":
                Stamp(run);
                break;
            case "scatter":
                Scatter(run);
                break;
            case "place":
                Place(run);
                break;
            case "wfc":
                Wfc(run);
                break;
            default:
                throw new ArgumentException($"'{step}' is not a generator step.");
        }
    }

    private static void Fill(LayerRun run)
    {
        GenCanvas canvas = run.Canvas;
        GenTerrain terrain = run.Terrain("terrain");
        List<(int X, int Y)> cells = Cells(run, null);
        foreach ((int x, int y) in cells)
        {
            canvas.SetTerrain(x, y, terrain);
        }
    }

    private static void Noise(LayerRun run)
    {
        GenCanvas canvas = run.Canvas;
        string channel = run.Text("channel");
        INoise noise = Noises.Create(run.Json.GetProperty("noise"), run.Random.Child("noise"));
        foreach ((int x, int y) in Cells(run, null))
        {
            canvas.SetChannel(channel, x, y, noise.Sample(Fixed.FromInt(x) + Fixed.Half, Fixed.FromInt(y) + Fixed.Half));
        }
    }

    private static void Cellular(LayerRun run)
    {
        GenCanvas canvas = run.Canvas;
        GenTerrain solid = run.Terrain("solid");
        GenTerrain open = run.Terrain("open");
        long fill = Fixed.From(run.Number("fill", 0.45m));
        int passes = run.Integer("passes", 4);
        int birth = run.Integer("birth", 5);
        int survive = run.Integer("survive", 4);
        bool border = run.Flag("border", true);
        List<(int X, int Y)> cells = Cells(run, null);
        bool[] working = new bool[canvas.Width * canvas.Height];
        bool[] wall = new bool[canvas.Width * canvas.Height];
        for (int y = 0; y < canvas.Height; y++)
        {
            for (int x = 0; x < canvas.Width; x++)
            {
                wall[(y * canvas.Width) + x] = canvas.TerrainAt(x, y).Solid;
            }
        }

        foreach ((int x, int y) in cells)
        {
            working[(y * canvas.Width) + x] = true;
            wall[(y * canvas.Width) + x] = run.Random.CellUnit(x, y) < fill;
        }

        for (int pass = 0; pass < passes; pass++)
        {
            bool[] next = (bool[])wall.Clone();
            foreach ((int x, int y) in cells)
            {
                int around = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0)
                        {
                            continue;
                        }

                        int nx = x + dx;
                        int ny = y + dy;
                        around += canvas.InBounds(nx, ny) ? (wall[(ny * canvas.Width) + nx] ? 1 : 0) : (border ? 1 : 0);
                    }
                }

                int index = (y * canvas.Width) + x;
                next[index] = wall[index] ? around >= survive : around >= birth;
            }

            wall = next;
        }

        foreach ((int x, int y) in cells)
        {
            canvas.SetTerrain(x, y, wall[(y * canvas.Width) + x] ? solid : open);
        }
    }

    private static void Regions(LayerRun run)
    {
        GenCanvas canvas = run.Canvas;
        HashSet<int> grouped = run.Json.TryGetProperty("terrain", out JsonElement names)
            ? names.EnumerateArray().Select(name => run.TerrainNamed(name.GetString()!).Index).ToHashSet()
            : canvas.Terrains.Where(terrain => !terrain.Solid).Select(terrain => terrain.Index).ToHashSet();
        bool[] member = new bool[canvas.Width * canvas.Height];
        foreach ((int x, int y) in Cells(run, null))
        {
            member[(y * canvas.Width) + x] = grouped.Contains(canvas.TerrainAt(x, y).Index);
        }

        List<List<(int X, int Y)>> groups = [];
        bool[] seen = new bool[member.Length];
        for (int y = 0; y < canvas.Height; y++)
        {
            for (int x = 0; x < canvas.Width; x++)
            {
                int start = (y * canvas.Width) + x;
                if (!member[start] || seen[start])
                {
                    continue;
                }

                List<(int X, int Y)> group = [];
                Queue<(int X, int Y)> frontier = new();
                frontier.Enqueue((x, y));
                seen[start] = true;
                while (frontier.Count > 0)
                {
                    (int cx, int cy) = frontier.Dequeue();
                    group.Add((cx, cy));
                    foreach ((int nx, int ny) in canvas.Orthogonal(cx, cy))
                    {
                        int next = (ny * canvas.Width) + nx;
                        if (member[next] && !seen[next])
                        {
                            seen[next] = true;
                            frontier.Enqueue((nx, ny));
                        }
                    }
                }

                groups.Add(group);
            }
        }

        string keep = run.OptionalText("keep") ?? "all";
        int minSize = run.Integer("min_size", 0);
        List<(int X, int Y)>? largest = groups.OrderByDescending(group => group.Count).FirstOrDefault();
        string? feature = run.OptionalText("feature");
        foreach (List<(int X, int Y)> group in groups)
        {
            bool dropped = (keep == "largest" && group != largest) || group.Count < minSize;
            if (dropped)
            {
                GenTerrain fill = run.Terrain("fill");
                foreach ((int x, int y) in group)
                {
                    canvas.SetTerrain(x, y, fill);
                    canvas.SetRegion(x, y, 0);
                }

                continue;
            }

            int region = canvas.NewRegion();
            foreach ((int x, int y) in group)
            {
                canvas.SetRegion(x, y, region);
            }

            if (feature is not null)
            {
                (int cx, int cy) = Centre(group);
                canvas.AddFeature(feature, cx, cy);
            }
        }
    }

    private static void Rooms(LayerRun run)
    {
        GenCanvas canvas = run.Canvas;
        int count = (int)decimal.Floor(run.Value("count").Number);
        JsonElement width = run.Json.GetProperty("width");
        JsonElement height = run.Json.GetProperty("height");
        (int minWidth, int maxWidth) = (width[0].GetInt32(), width[1].GetInt32());
        (int minHeight, int maxHeight) = (height[0].GetInt32(), height[1].GetInt32());
        GenTerrain floor = run.Terrain("terrain");
        int spacing = run.Integer("spacing", 1);
        int tries = run.Integer("tries", 30);
        string? feature = run.OptionalText("feature");
        using ITalesRandomStream stream = run.Random.Stream();
        for (int room = 0; room < count; room++)
        {
            for (int attempt = 0; attempt < tries; attempt++)
            {
                int w = minWidth + (int)stream.NextBounded((uint)(maxWidth - minWidth + 1));
                int h = minHeight + (int)stream.NextBounded((uint)(maxHeight - minHeight + 1));
                int spanX = canvas.Width - w - (2 * spacing) + 1;
                int spanY = canvas.Height - h - (2 * spacing) + 1;
                if (spanX <= 0 || spanY <= 0)
                {
                    continue;
                }

                int left = spacing + (int)stream.NextBounded((uint)spanX);
                int top = spacing + (int)stream.NextBounded((uint)spanY);
                if (!RoomFits(run, left, top, w, h, spacing))
                {
                    continue;
                }

                int region = canvas.NewRegion();
                for (int y = top; y < top + h; y++)
                {
                    for (int x = left; x < left + w; x++)
                    {
                        canvas.SetTerrain(x, y, floor);
                        canvas.SetRegion(x, y, region);
                    }
                }

                if (feature is not null)
                {
                    canvas.AddFeature(feature, left + (w / 2), top + (h / 2));
                }

                break;
            }
        }
    }

    private static bool RoomFits(LayerRun run, int left, int top, int w, int h, int spacing)
    {
        GenCanvas canvas = run.Canvas;
        for (int y = top - spacing; y < top + h + spacing; y++)
        {
            for (int x = left - spacing; x < left + w + spacing; x++)
            {
                if (canvas.InBounds(x, y) && ((canvas.RegionAt(x, y) > 0 && canvas.Passable(x, y)) || canvas.IsLocked(x, y)))
                {
                    return false;
                }
            }
        }

        for (int y = top; y < top + h; y++)
        {
            for (int x = left; x < left + w; x++)
            {
                if (!run.Where(x, y, (cx, cy) => canvas.TerrainAt(cx, cy).Solid))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static void Connect(LayerRun run)
    {
        GenCanvas canvas = run.Canvas;
        GenTerrain corridor = run.Terrain("terrain");
        long loops = Fixed.From(run.Number("loops", 0));
        long doors = Fixed.From(run.Number("doors", 0));
        int dig = Math.Max(1, (int)decimal.Floor(run.Number("dig", 4)));

        Dictionary<int, List<(int X, int Y)>> regions = [];
        for (int y = 0; y < canvas.Height; y++)
        {
            for (int x = 0; x < canvas.Width; x++)
            {
                int region = canvas.RegionAt(x, y);
                if (region > 0 && canvas.Passable(x, y))
                {
                    if (!regions.TryGetValue(region, out List<(int X, int Y)>? cells))
                    {
                        cells = [];
                        regions[region] = cells;
                    }

                    cells.Add((x, y));
                }
            }
        }

        List<int> ids = regions.Keys.Order().ToList();
        if (ids.Count < 2)
        {
            return;
        }

        Dictionary<int, (int X, int Y)> centres = ids.ToDictionary(id => id, id => Centre(regions[id]));
        List<(int Distance, int A, int B)> links = [];
        for (int i = 0; i < ids.Count; i++)
        {
            for (int j = i + 1; j < ids.Count; j++)
            {
                (int ax, int ay) = centres[ids[i]];
                (int bx, int by) = centres[ids[j]];
                links.Add((Math.Abs(ax - bx) + Math.Abs(ay - by), ids[i], ids[j]));
            }
        }

        links.Sort();
        Dictionary<int, int> parent = ids.ToDictionary(id => id, id => id);
        int Root(int id)
        {
            while (parent[id] != id)
            {
                id = parent[id];
            }

            return id;
        }

        List<(int A, int B)> dug = [];
        HashSet<(int, int)> tree = [];
        foreach ((_, int a, int b) in links)
        {
            int ra = Root(a);
            int rb = Root(b);
            if (ra != rb)
            {
                parent[ra] = rb;
                dug.Add((a, b));
                tree.Add((a, b));
            }
        }

        // Loops: each region's two nearest other regions are candidates.
        HashSet<(int, int)> candidates = [];
        foreach (int id in ids)
        {
            foreach ((_, int a, int b) in links.Where(link => link.A == id || link.B == id).Take(2))
            {
                candidates.Add((a, b));
            }
        }

        foreach ((_, int a, int b) in links)
        {
            if (candidates.Contains((a, b)) && !tree.Contains((a, b)) && run.Random.Draw($"loop.{a}.{b}", (uint)Fixed.One) < loops)
            {
                dug.Add((a, b));
            }
        }

        foreach ((int a, int b) in dug)
        {
            List<(int X, int Y)> path = Dig(canvas, centres[a], centres[b], dig);
            for (int i = 0; i < path.Count; i++)
            {
                (int x, int y) = path[i];
                if (canvas.TerrainAt(x, y).Solid)
                {
                    canvas.SetTerrain(x, y, corridor);
                }

                if (i == 0)
                {
                    continue;
                }

                (int px, int py) = path[i - 1];
                if (canvas.RegionAt(px, py) != canvas.RegionAt(x, y) && canvas.EdgeBetween(px, py, x, y) is null)
                {
                    bool door = run.Random.Draw($"door.{px}.{py}.{x}.{y}", (uint)Fixed.One) < doors;
                    canvas.MarkEdge(px, py, x, y, door ? GenEdge.Door : GenEdge.Open);
                }
            }
        }
    }

    /// <summary>The cheapest path between two cells, walking passable cells for 1 and digging solid ones for <paramref name="dig"/>.</summary>
    private static List<(int X, int Y)> Dig(GenCanvas canvas, (int X, int Y) from, (int X, int Y) to, int dig)
    {
        int size = canvas.Width * canvas.Height;
        long[] cost = new long[size];
        int[] previous = new int[size];
        Array.Fill(cost, long.MaxValue);
        Array.Fill(previous, -1);
        int start = (from.Y * canvas.Width) + from.X;
        int goal = (to.Y * canvas.Width) + to.X;
        cost[start] = 0;
        PriorityQueue<int, (long Cost, int Cell)> open = new();
        open.Enqueue(start, (0, start));
        while (open.TryDequeue(out int current, out (long Cost, int Cell) priority))
        {
            if (priority.Cost > cost[current])
            {
                continue;
            }

            if (current == goal)
            {
                break;
            }

            int cx = current % canvas.Width;
            int cy = current / canvas.Width;
            foreach ((int nx, int ny) in canvas.Orthogonal(cx, cy))
            {
                // Hand-made content is walked only through its own openings, and its rock isn't dug.
                if (canvas.EdgeBetween(cx, cy, nx, ny) == GenEdge.Wall || (canvas.IsLocked(nx, ny) && canvas.TerrainAt(nx, ny).Solid))
                {
                    continue;
                }

                int next = (ny * canvas.Width) + nx;
                long step = cost[current] + (canvas.TerrainAt(nx, ny).Solid ? dig : 1);
                if (step < cost[next])
                {
                    cost[next] = step;
                    previous[next] = current;
                    open.Enqueue(next, (step, next));
                }
            }
        }

        List<(int X, int Y)> path = [];
        for (int cell = goal; cell != -1; cell = previous[cell])
        {
            path.Add((cell % canvas.Width, cell / canvas.Width));
            if (cell == start)
            {
                break;
            }
        }

        path.Reverse();
        return path;
    }

    private static void Stamp(LayerRun run)
    {
        GenCanvas canvas = run.Canvas;
        JsonElement entries = run.Json.GetProperty("fragments");
        List<(Definition Fragment, long Weight)> choices = [];
        for (int i = 0; i < entries.GetArrayLength(); i++)
        {
            Definition fragment = run.Rules.Reference(run.Generator, $"{run.Path}.fragments[{i}].fragment");
            long weight = entries[i].TryGetProperty("weight", out _)
                ? Fixed.From(run.Value("weight", $"{run.Path}.fragments[{i}].weight").Number)
                : Fixed.One;
            if (weight > 0)
            {
                choices.Add((fragment, weight));
            }
        }

        int count = (int)decimal.Floor(run.Number("count", 1));
        bool rotate = run.Flag("rotate", false);
        bool region = run.Flag("region", true);
        for (int placement = 0; placement < count && choices.Count > 0; placement++)
        {
            long total = choices.Sum(choice => choice.Weight);
            long draw = (long)run.Random.DrawWide($"pick.{placement}", (ulong)total);
            Definition chosen = choices.First(choice => (draw -= choice.Weight) < 0).Fragment;
            List<string> rows = chosen.Json.GetProperty("rows").EnumerateArray().Select(row => row.GetString()!).ToList();
            if (rotate)
            {
                int turns = (int)run.Random.Draw($"turn.{placement}", 4);
                for (int turn = 0; turn < turns; turn++)
                {
                    rows = TurnClockwise(rows);
                }
            }

            (int X, int Y)? at = null;
            if (run.Json.TryGetProperty("at", out JsonElement fixedAt))
            {
                at = (fixedAt[0].GetInt32(), fixedAt[1].GetInt32());
            }
            else
            {
                List<(int X, int Y)> fits = [];
                for (int top = 0; top + rows.Count <= canvas.Height; top++)
                {
                    for (int left = 0; left + rows[0].Length <= canvas.Width; left++)
                    {
                        if (FragmentFits(run, rows, left, top))
                        {
                            fits.Add((left, top));
                        }
                    }
                }

                if (fits.Count > 0)
                {
                    at = fits[(int)run.Random.Draw($"at.{placement}", (uint)fits.Count)];
                }
            }

            if (at is (int x0, int y0))
            {
                Apply(run, chosen, rows, x0, y0, region);
            }
        }
    }

    private static bool FragmentFits(LayerRun run, List<string> rows, int left, int top)
    {
        for (int y = 0; y < rows.Count; y++)
        {
            for (int x = 0; x < rows[y].Length; x++)
            {
                if (rows[y][x] != ' ' && (run.Canvas.IsLocked(left + x, top + y) || (run.Has("where") && !run.ValueAt("where", left + x, top + y).Boolean)))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static void Apply(LayerRun run, Definition fragment, List<string> rows, int left, int top, bool region)
    {
        GenCanvas canvas = run.Canvas;
        Dictionary<char, string> legend = fragment.Json.GetProperty("legend").EnumerateObject().ToDictionary(entry => entry.Name[0], entry => entry.Value.GetString()!);
        Dictionary<char, string> features = fragment.Json.TryGetProperty("features", out JsonElement named)
            ? named.EnumerateObject().ToDictionary(entry => entry.Name[0], entry => entry.Value.GetString()!)
            : [];
        int number = region ? canvas.NewRegion() : 0;
        for (int y = 0; y < rows.Count; y++)
        {
            for (int x = 0; x < rows[y].Length; x++)
            {
                char glyph = rows[y][x];
                int cx = left + x;
                int cy = top + y;
                if (glyph == ' ' || !canvas.InBounds(cx, cy))
                {
                    continue;
                }

                GenTerrain terrain = run.TerrainNamed(legend[glyph]);
                canvas.SetTerrain(cx, cy, terrain);
                if (region && !terrain.Solid)
                {
                    canvas.SetRegion(cx, cy, number);
                }

                if (features.TryGetValue(glyph, out string? feature))
                {
                    canvas.AddFeature(feature, cx, cy);
                }
            }
        }
    }

    private static List<string> TurnClockwise(List<string> rows)
    {
        int height = rows.Count;
        int width = rows[0].Length;
        List<string> turned = [];
        for (int x = 0; x < width; x++)
        {
            char[] row = new char[height];
            for (int y = 0; y < height; y++)
            {
                row[y] = rows[height - 1 - y][x];
            }

            turned.Add(new string(row));
        }

        return turned;
    }

    private static void Scatter(LayerRun run)
    {
        GenCanvas canvas = run.Canvas;
        GenTerrain? terrain = run.Has("terrain") ? run.Terrain("terrain") : null;
        string? feature = run.OptionalText("feature");
        foreach ((int x, int y) in Cells(run, null))
        {
            long chance = Fixed.From(run.ValueAt("chance", x, y).Number);
            if (run.Random.CellUnit(x, y) >= chance)
            {
                continue;
            }

            if (terrain is not null)
            {
                canvas.SetTerrain(x, y, terrain);
            }

            if (feature is not null)
            {
                canvas.AddFeature(feature, x, y);
            }
        }
    }

    private static void Place(LayerRun run)
    {
        GenCanvas canvas = run.Canvas;
        string feature = run.Text("feature");
        int count = (int)decimal.Floor(run.Number("count", 1));
        bool best = run.OptionalText("pick") == "best";
        int spacing = run.Integer("spacing", 0);
        GenTerrain? terrain = run.Has("terrain") ? run.Terrain("terrain") : null;
        for (int placement = 0; placement < count; placement++)
        {
            List<(int X, int Y, long Weight)> candidates = [];
            foreach ((int x, int y) in Cells(run, null))
            {
                if (!canvas.Passable(x, y) || canvas.FeatureAt(x, y) is not null)
                {
                    continue;
                }

                if (spacing > 0 && canvas.Features.Any(other => other.Kind == feature && Math.Max(Math.Abs(other.X - x), Math.Abs(other.Y - y)) < spacing))
                {
                    continue;
                }

                long weight = run.Has("weight") ? Fixed.From(run.ValueAt("weight", x, y).Number) : Fixed.One;
                if (weight > 0)
                {
                    candidates.Add((x, y, weight));
                }
            }

            if (candidates.Count == 0)
            {
                return;
            }

            (int X, int Y, long Weight) chosen;
            if (best)
            {
                long top = candidates.Max(candidate => candidate.Weight);
                List<(int X, int Y, long Weight)> heaviest = candidates.Where(candidate => candidate.Weight == top).ToList();
                chosen = heaviest[(int)run.Random.Draw($"pick.{placement}", (uint)heaviest.Count)];
            }
            else
            {
                long total = candidates.Sum(candidate => candidate.Weight);
                long draw = (long)run.Random.DrawWide($"pick.{placement}", (ulong)total);
                chosen = candidates.First(candidate => (draw -= candidate.Weight) < 0);
            }

            if (terrain is not null)
            {
                canvas.SetTerrain(chosen.X, chosen.Y, terrain);
            }

            canvas.AddFeature(feature, chosen.X, chosen.Y);
        }
    }

    /// <summary>The cells "where" holds for, in row order; without it, the fallback's cells (every cell without one).</summary>
    private static List<(int X, int Y)> Cells(LayerRun run, Func<int, int, bool>? fallback)
    {
        List<(int X, int Y)> cells = [];
        for (int y = 0; y < run.Canvas.Height; y++)
        {
            for (int x = 0; x < run.Canvas.Width; x++)
            {
                if (run.Where(x, y, fallback))
                {
                    cells.Add((x, y));
                }
            }
        }

        return cells;
    }

    /// <summary>The cell of a group nearest its centre, the first in row order on a tie.</summary>
    private static (int X, int Y) Centre(IReadOnlyList<(int X, int Y)> cells)
    {
        long sumX = cells.Sum(cell => (long)cell.X);
        long sumY = cells.Sum(cell => (long)cell.Y);
        long n = cells.Count;
        return cells
            .OrderBy(cell => Math.Abs((cell.X * n) - sumX) + Math.Abs((cell.Y * n) - sumY))
            .ThenBy(cell => cell.Y)
            .ThenBy(cell => cell.X)
            .First();
    }
}
