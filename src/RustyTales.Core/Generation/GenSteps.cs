using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Generation;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Generation;

/// <summary>
/// The built-in steps a generator layer can run (<c>tales schema gen-steps</c>),
/// which <see cref="Domains.GenerationDomain"/> registers. Each reads its fields
/// from the <see cref="GenLayer"/>, draws only from the layer's scope and
/// changes only the canvas. Adding a built-in step is its shape in
/// <see cref="GenerationTypes"/>, a method here (or in its own part, such as
/// <c>GenSteps.Wfc.cs</c>) and a line in the generation domain.
/// </summary>
public static partial class GenSteps
{
    internal static void Fill(GenLayer run)
    {
        GenCanvas canvas = run.Canvas;
        GenTerrain terrain = run.Terrain("terrain");
        List<(int X, int Y)> cells = Cells(run, null);
        foreach ((int x, int y) in cells)
        {
            canvas.SetTerrain(x, y, terrain);
        }
    }

    internal static void Noise(GenLayer run)
    {
        GenCanvas canvas = run.Canvas;
        string channel = run.Text("channel");
        INoise noise = Noises.Create(run.Json.GetProperty("noise"), run.Random.Child("noise"));
        foreach ((int x, int y) in Cells(run, null))
        {
            canvas.SetChannel(channel, x, y, noise.Sample(Fixed.FromInt(x) + Fixed.Half, Fixed.FromInt(y) + Fixed.Half));
        }
    }

    internal static void Cellular(GenLayer run)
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

    internal static void Regions(GenLayer run)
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
        JsonElement? fields = run.Json.TryGetProperty("fields", out JsonElement featureFields) ? featureFields : null;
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
                canvas.AddFeature(feature, cx, cy, fields);
            }
        }
    }

    internal static void Rooms(GenLayer run)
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
        JsonElement? fields = run.Json.TryGetProperty("fields", out JsonElement featureFields) ? featureFields : null;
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
                    canvas.AddFeature(feature, left + (w / 2), top + (h / 2), fields);
                }

                break;
            }
        }
    }

    private static bool RoomFits(GenLayer run, int left, int top, int w, int h, int spacing)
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

    internal static void Connect(GenLayer run)
    {
        GenCanvas canvas = run.Canvas;
        GenTerrain corridor = run.Terrain("terrain");
        long loops = Fixed.From(run.Number("loops", 0));
        long doors = Fixed.From(run.Number("doors", 0));
        JsonElement? doorFields = run.Json.TryGetProperty("door_fields", out JsonElement givenDoorFields) ? givenDoorFields : null;
        bool hasLoopDoors = run.Json.TryGetProperty("loop_doors", out _);
        long loopDoors = hasLoopDoors ? Fixed.From(run.Number("loop_doors", 0)) : doors;
        bool hasLoopEdge = run.Json.TryGetProperty("loop_edge", out JsonElement loopEdgeEl);
        string loopEdgeKind = hasLoopEdge ? loopEdgeEl.GetString()! : "door";
        bool hasLoopDoorFields = run.Json.TryGetProperty("loop_door_fields", out JsonElement givenLoopDoorFields);
        JsonElement? loopDoorFields = hasLoopDoorFields
            ? givenLoopDoorFields
            : (hasLoopDoors || hasLoopEdge ? null : doorFields);
        int minCorridorLength = run.Json.TryGetProperty("min_corridor_length", out JsonElement minCorrEl)
            ? Math.Max(0, minCorrEl.GetInt32())
            : 0;
        bool noDoubleDoors = run.Json.TryGetProperty("no_double_doors", out JsonElement noDblEl)
            && noDblEl.ValueKind == JsonValueKind.True;
        int effectiveMinCorridor = noDoubleDoors ? Math.Max(3, minCorridorLength) : minCorridorLength;
        int dig = Math.Max(1, (int)decimal.Floor(run.Number("dig", 4)));
        bool wideDoorsOpen = run.Json.TryGetProperty("wide_doors", out JsonElement wdEl) && wdEl.GetString() == "open";
        bool hasLoopWidth = run.Json.TryGetProperty("loop_width", out _);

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

        List<(int A, int B, bool IsLoop)> dug = [];
        HashSet<(int, int)> tree = [];
        foreach ((_, int a, int b) in links)
        {
            int ra = Root(a);
            int rb = Root(b);
            if (ra != rb)
            {
                parent[ra] = rb;
                dug.Add((a, b, false));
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
                dug.Add((a, b, true));
            }
        }

        static bool CellTouchesDoor(GenCanvas c, int cx, int cy)
        {
            (int Dx, int Dy)[] adj = [(0, -1), (1, 0), (0, 1), (-1, 0)];
            foreach ((int dx, int dy) in adj)
            {
                int nx = cx + dx;
                int ny = cy + dy;
                if (c.InBounds(nx, ny) && c.EdgeBetween(cx, cy, nx, ny) is GenEdge.Door or GenEdge.Secret)
                {
                    return true;
                }
            }

            return false;
        }

        foreach ((int a, int b, bool isLoop) in dug)
        {
            List<(int X, int Y)> path = Dig(canvas, centres[a], centres[b], dig);
            int linkWidth = ResolveCorridorWidth(run, isLoop && hasLoopWidth ? "loop_width" : "width", $"width.{a}.{b}");
            int lastDoorIndex = -10000;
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
                GenEdge? placedThreshold = null;
                JsonElement? placedFields = null;
                if (canvas.RegionAt(px, py) != canvas.RegionAt(x, y) && canvas.EdgeBetween(px, py, x, y) is null)
                {
                    bool blockedBySpacing = (effectiveMinCorridor > 0 && (i - lastDoorIndex) < effectiveMinCorridor)
                        || (noDoubleDoors && (CellTouchesDoor(canvas, px, py) || CellTouchesDoor(canvas, x, y)));
                    if (isLoop)
                    {
                        bool markLoopDoor = !blockedBySpacing && loopEdgeKind != "open" && run.Random.Draw($"door.{px}.{py}.{x}.{y}", (uint)Fixed.One) < loopDoors;
                        if (markLoopDoor)
                        {
                            GenEdge edge = loopEdgeKind == "secret" ? GenEdge.Secret : GenEdge.Door;
                            JsonElement? edgeFields = edge == GenEdge.Door ? loopDoorFields : null;
                            if (linkWidth > 1 && wideDoorsOpen && edge == GenEdge.Door && !IsLockedDoorFields(edgeFields))
                            {
                                edge = GenEdge.Open;
                                edgeFields = null;
                            }

                            canvas.MarkEdge(px, py, x, y, edge, edgeFields);
                            placedThreshold = edge;
                            placedFields = edgeFields;
                            if (edge != GenEdge.Open)
                            {
                                lastDoorIndex = i;
                            }
                        }
                        else
                        {
                            canvas.MarkEdge(px, py, x, y, GenEdge.Open);
                            placedThreshold = GenEdge.Open;
                        }
                    }
                    else
                    {
                        bool door = !blockedBySpacing && run.Random.Draw($"door.{px}.{py}.{x}.{y}", (uint)Fixed.One) < doors;
                        GenEdge edge = door ? GenEdge.Door : GenEdge.Open;
                        JsonElement? edgeFields = door ? doorFields : null;
                        if (linkWidth > 1 && wideDoorsOpen && edge == GenEdge.Door && !IsLockedDoorFields(edgeFields))
                        {
                            edge = GenEdge.Open;
                            edgeFields = null;
                        }

                        canvas.MarkEdge(px, py, x, y, edge, edgeFields);
                        placedThreshold = edge;
                        placedFields = edgeFields;
                        if (edge != GenEdge.Open)
                        {
                            lastDoorIndex = i;
                        }
                    }
                }

                if (linkWidth > 1)
                {
                    WidenCorridorStep(canvas, path, i, linkWidth, corridor, corridorRegion: 0, placedThreshold, placedFields);
                }
            }
        }
    }

    private static bool IsLockedDoorFields(JsonElement? fields)
    {
        if (fields is not JsonElement f || f.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (f.TryGetProperty("locked", out JsonElement lockedEl) && lockedEl.ValueKind == JsonValueKind.False)
        {
            return false;
        }

        return (f.TryGetProperty("locked", out JsonElement l2) && l2.ValueKind == JsonValueKind.True)
            || f.TryGetProperty("key", out _)
            || f.TryGetProperty("pick", out _)
            || f.TryGetProperty("force", out _)
            || f.TryGetProperty("event", out _)
            || f.TryGetProperty("open_when", out _);
    }

    private static int ResolveCorridorWidth(GenLayer run, string field, string drawKey)
    {
        if (!run.Json.TryGetProperty(field, out JsonElement el))
        {
            return 1;
        }

        if (el.ValueKind == JsonValueKind.Array)
        {
            int lo = Math.Clamp(el[0].GetInt32(), 1, 5);
            int hi = Math.Clamp(el[1].GetInt32(), lo, 5);
            if (lo == hi)
            {
                return lo;
            }

            return lo + (int)run.Random.Draw(drawKey, (uint)(hi - lo + 1));
        }

        return Math.Clamp((int)decimal.Floor(run.Number(field, 1)), 1, 5);
    }

    private static int[] WidthOffsets(int width) => width switch
    {
        2 => [1],
        3 => [-1, 1],
        4 => [-1, 1, 2],
        >= 5 => [-2, -1, 1, 2],
        _ => [],
    };

    private static void WidenCorridorStep(
        GenCanvas canvas,
        List<(int X, int Y)> path,
        int index,
        int width,
        GenTerrain corridor,
        int corridorRegion,
        GenEdge? centerlineThreshold,
        JsonElement? thresholdFields)
    {
        (int px, int py) = path[index - 1];
        (int x, int y) = path[index];
        int sdx = x - px;
        int sdy = y - py;
        int pdx = -sdy;
        int pdy = sdx;
        int[] offsets = WidthOffsets(width);

        // If the corridor turns at (px, py) or (x, y), fill the corner footprint cleanly without leaving pinch points.
        bool isTurn = index + 1 < path.Count && ((path[index + 1].X - x) != sdx || (path[index + 1].Y - y) != sdy);

        bool CanCarveInterior(int cx, int cy) =>
            cx >= 1 && cx < canvas.Width - 1
            && cy >= 1 && cy < canvas.Height - 1
            && !canvas.IsLocked(cx, cy);

        foreach (int rawOff in offsets)
        {
            int off = rawOff;
            // For width 2, if +1 hits border/locked, flip to -1 so the corridor stays 2 wide along edges.
            if (width == 2 && !CanCarveInterior(x + (pdx * off), y + (pdy * off)))
            {
                off = -off;
            }

            int ex = x + (pdx * off);
            int ey = y + (pdy * off);
            int epx = px + (pdx * off);
            int epy = py + (pdy * off);

            if (CanCarveInterior(ex, ey) && canvas.TerrainAt(ex, ey).Solid)
            {
                canvas.SetTerrain(ex, ey, corridor);
                if (corridorRegion > 0)
                {
                    canvas.SetRegion(ex, ey, corridorRegion);
                }
            }

            if (CanCarveInterior(epx, epy) && canvas.TerrainAt(epx, epy).Solid)
            {
                canvas.SetTerrain(epx, epy, corridor);
                if (corridorRegion > 0)
                {
                    canvas.SetRegion(epx, epy, corridorRegion);
                }
            }

            // Connect the widened cell laterally to the centerline when both are passable and share corridor/different region.
            if (canvas.InBounds(ex, ey) && canvas.Passable(ex, ey) && canvas.Passable(x, y)
                && canvas.RegionAt(ex, ey) != canvas.RegionAt(x, y) && canvas.EdgeBetween(ex, ey, x, y) is null
                && (canvas.RegionAt(ex, ey) == corridorRegion || canvas.RegionAt(x, y) == corridorRegion))
            {
                canvas.MarkEdge(ex, ey, x, y, GenEdge.Open);
            }

            // Propagate threshold openings/doors across the widened corridor span.
            if (centerlineThreshold is GenEdge thresh
                && canvas.InBounds(epx, epy) && canvas.InBounds(ex, ey)
                && canvas.Passable(epx, epy) && canvas.Passable(ex, ey)
                && canvas.RegionAt(epx, epy) != canvas.RegionAt(ex, ey)
                && canvas.EdgeBetween(epx, epy, ex, ey) is null)
            {
                canvas.MarkEdge(epx, epy, ex, ey, thresh, thresholdFields);
            }
        }

        if (isTurn)
        {
            int nextDx = path[index + 1].X - x;
            int nextDy = path[index + 1].Y - y;
            int nPdx = -nextDy;
            int nPdy = nextDx;
            foreach (int o1 in offsets)
            {
                foreach (int o2 in offsets)
                {
                    int cx = x + (pdx * o1) + (nPdx * o2);
                    int cy = y + (pdy * o1) + (nPdy * o2);
                    if (CanCarveInterior(cx, cy) && canvas.TerrainAt(cx, cy).Solid)
                    {
                        canvas.SetTerrain(cx, cy, corridor);
                        if (corridorRegion > 0)
                        {
                            canvas.SetRegion(cx, cy, corridorRegion);
                        }
                    }
                }
            }
        }
    }

    internal static void MarkPath(GenLayer run)
    {
        GenCanvas canvas = run.Canvas;
        string fromKind = run.Json.GetProperty("from").GetString()!;
        string toKind = run.Json.GetProperty("to").GetString()!;
        string channel = run.Json.TryGetProperty("channel", out JsonElement chEl) && chEl.ValueKind == JsonValueKind.String
            ? chEl.GetString()!
            : "main_path";
        string? feature = run.Json.TryGetProperty("feature", out JsonElement featEl) && featEl.ValueKind == JsonValueKind.String
            ? featEl.GetString()
            : null;
        long markValue = Fixed.From(run.Number("value", 1));
        int radius = run.Json.TryGetProperty("radius", out JsonElement radEl) ? Math.Max(0, radEl.GetInt32()) : 0;
        bool throughDoors = !run.Json.TryGetProperty("through_doors", out JsonElement tdEl) || tdEl.GetBoolean();
        bool avoidLocked = run.Json.TryGetProperty("avoid_locked_doors", out JsonElement alEl) && alEl.GetBoolean();

        List<(int X, int Y)> starts = canvas.Features
            .Where(f => f.Kind == fromKind && canvas.Passable(f.X, f.Y))
            .Select(f => (f.X, f.Y))
            .Distinct()
            .ToList();
        HashSet<(int X, int Y)> goals = canvas.Features
            .Where(f => f.Kind == toKind && canvas.Passable(f.X, f.Y))
            .Select(f => (f.X, f.Y))
            .ToHashSet();
        if (starts.Count == 0 || goals.Count == 0)
        {
            return;
        }

        static bool IsLockedDoor(JsonElement? fields)
        {
            if (fields is not JsonElement f || f.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (f.TryGetProperty("locked", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.False)
            {
                return false;
            }

            return (f.TryGetProperty("locked", out JsonElement lTrue) && lTrue.ValueKind == JsonValueKind.True)
                || f.TryGetProperty("key", out _)
                || f.TryGetProperty("open_when", out _);
        }

        bool CanStep((int X, int Y) a, (int X, int Y) b)
        {
            if (!canvas.InBounds(b.X, b.Y) || !canvas.Passable(b.X, b.Y))
            {
                return false;
            }

            GenEdge? edge = canvas.EdgeBetween(a.X, a.Y, b.X, b.Y);
            if (edge == GenEdge.Wall)
            {
                return false;
            }

            if (edge is null && canvas.RegionWalls && canvas.RegionAt(a.X, a.Y) != canvas.RegionAt(b.X, b.Y))
            {
                return false;
            }

            if (edge is GenEdge marked && GenCanvas.IsOneWay(marked))
            {
                return GenCanvas.AllowsDirection(marked, a, b) && throughDoors;
            }

            if (edge == GenEdge.Secret)
            {
                return throughDoors;
            }

            if (edge == GenEdge.Door)
            {
                if (!throughDoors)
                {
                    return false;
                }

                if (avoidLocked && IsLockedDoor(canvas.EdgeFieldsBetween(a.X, a.Y, b.X, b.Y)))
                {
                    return false;
                }
            }

            return true;
        }

        Queue<(int X, int Y)> queue = new();
        Dictionary<(int X, int Y), (int X, int Y)?> parent = [];
        foreach ((int X, int Y) s in starts)
        {
            parent[s] = null;
            queue.Enqueue(s);
        }

        (int X, int Y)? reached = null;
        (int Dx, int Dy)[] dirs = [(0, -1), (1, 0), (0, 1), (-1, 0)];
        while (queue.Count > 0)
        {
            (int X, int Y) cur = queue.Dequeue();
            if (goals.Contains(cur))
            {
                reached = cur;
                break;
            }

            foreach ((int dx, int dy) in dirs)
            {
                (int X, int Y) next = (cur.X + dx, cur.Y + dy);
                if (!parent.ContainsKey(next) && CanStep(cur, next))
                {
                    parent[next] = cur;
                    queue.Enqueue(next);
                }
            }
        }

        if (reached is not (int gx, int gy))
        {
            return;
        }

        HashSet<(int X, int Y)> markedCells = [];
        (int X, int Y)? cursor = (gx, gy);
        while (cursor is (int cx, int cy))
        {
            markedCells.Add((cx, cy));
            cursor = parent[(cx, cy)];
        }

        if (radius > 0)
        {
            List<(int X, int Y)> basePath = markedCells.ToList();
            foreach ((int px, int py) in basePath)
            {
                for (int dy = -radius; dy <= radius; dy++)
                {
                    for (int dx = -radius; dx <= radius; dx++)
                    {
                        if (Math.Abs(dx) + Math.Abs(dy) > radius)
                        {
                            continue;
                        }

                        int nx = px + dx;
                        int ny = py + dy;
                        if (canvas.InBounds(nx, ny) && canvas.Passable(nx, ny))
                        {
                            markedCells.Add((nx, ny));
                        }
                    }
                }
            }
        }

        foreach ((int mx, int my) in markedCells.OrderBy(c => c.Y).ThenBy(c => c.X))
        {
            if (!string.IsNullOrWhiteSpace(channel))
            {
                canvas.SetChannel(channel, mx, my, markValue);
            }

            if (!string.IsNullOrWhiteSpace(feature) && !canvas.Features.Any(f => f.X == mx && f.Y == my && f.Kind == feature))
            {
                canvas.AddFeature(feature!, mx, my);
            }
        }
    }

    internal static void Shortcut(GenLayer run)
    {
        GenCanvas canvas = run.Canvas;
        string fromKind = run.Json.GetProperty("from").GetString()!;
        string toKind = run.Json.GetProperty("to").GetString()!;
        GenTerrain corridor = run.Terrain("terrain");
        string edgeKind = run.Json.TryGetProperty("edge", out JsonElement edgeEl) ? edgeEl.GetString()! : "one_way";
        int count = Math.Max(0, (int)decimal.Floor(run.Number("count", 1)));
        int? maxDig = run.Json.TryGetProperty("max_dig", out JsonElement maxDigEl) ? maxDigEl.GetInt32() : null;
        int dig = Math.Max(1, (int)decimal.Floor(run.Number("dig", 2)));
        bool wideDoorsOpen = run.Json.TryGetProperty("wide_doors", out JsonElement wdEl) && wdEl.GetString() == "open";
        JsonElement? doorFields = run.Json.TryGetProperty("door_fields", out JsonElement givenDoorFields) ? givenDoorFields : null;
        if (count == 0)
        {
            return;
        }

        List<GenFeature> fromFeatures = canvas.Features.Where(feature => feature.Kind == fromKind && canvas.Passable(feature.X, feature.Y)).ToList();
        List<GenFeature> toFeatures = canvas.Features.Where(feature => feature.Kind == toKind && canvas.Passable(feature.X, feature.Y)).ToList();
        if (fromFeatures.Count == 0 || toFeatures.Count == 0)
        {
            return;
        }

        HashSet<int> toRegions = toFeatures.Select(f => canvas.RegionAt(f.X, f.Y)).Where(r => r > 0).ToHashSet();
        HashSet<(int X, int Y)> goalCells = [];
        if (toRegions.Count > 0)
        {
            for (int y = 0; y < canvas.Height; y++)
            {
                for (int x = 0; x < canvas.Width; x++)
                {
                    if (canvas.Passable(x, y) && toRegions.Contains(canvas.RegionAt(x, y)))
                    {
                        goalCells.Add((x, y));
                    }
                }
            }
        }
        else
        {
            foreach (GenFeature feature in toFeatures)
            {
                goalCells.Add((feature.X, feature.Y));
            }
        }

        int carved = 0;
        HashSet<int> usedFromRegions = [];
        foreach (GenFeature fromFeature in fromFeatures)
        {
            if (carved >= count)
            {
                break;
            }

            int fromRegion = canvas.RegionAt(fromFeature.X, fromFeature.Y);
            if (fromRegion > 0 && !usedFromRegions.Add(fromRegion))
            {
                continue;
            }

            HashSet<(int X, int Y)> startCells = [];
            if (fromRegion > 0 && !toRegions.Contains(fromRegion))
            {
                for (int y = 0; y < canvas.Height; y++)
                {
                    for (int x = 0; x < canvas.Width; x++)
                    {
                        if (canvas.Passable(x, y) && canvas.RegionAt(x, y) == fromRegion)
                        {
                            startCells.Add((x, y));
                        }
                    }
                }
            }
            else
            {
                startCells.Add((fromFeature.X, fromFeature.Y));
            }

            // Primary pass: route strictly through solid cells (or across a shared unmarked wall)
            // so the shortcut never piggybacks on an existing locked corridor.
            List<(int X, int Y)> path = DigShortcut(canvas, startCells, goalCells, dig, solidOnly: true);
            if (path.Count < 2)
            {
                path = DigShortcut(canvas, startCells, goalCells, dig, solidOnly: false);
            }

            if (path.Count < 2)
            {
                continue;
            }

            int solidDug = 0;
            for (int i = 1; i < path.Count - 1; i++)
            {
                if (canvas.TerrainAt(path[i].X, path[i].Y).Solid)
                {
                    solidDug++;
                }
            }

            if (maxDig is int limit && solidDug > limit)
            {
                continue;
            }

            int shortcutWidth = ResolveCorridorWidth(run, "width", $"shortcut_width.{carved}");
            int shortcutRegion = solidDug > 0 ? canvas.NewRegion() : 0;
            for (int i = 1; i < path.Count - 1; i++)
            {
                (int x, int y) = path[i];
                if (canvas.TerrainAt(x, y).Solid)
                {
                    canvas.SetTerrain(x, y, corridor);
                    canvas.SetRegion(x, y, shortcutRegion);
                }
            }

            for (int i = 1; i < path.Count - 1; i++)
            {
                (int px, int py) = path[i - 1];
                (int x, int y) = path[i];
                GenEdge? opened = null;
                if (canvas.RegionAt(px, py) != canvas.RegionAt(x, y) && canvas.EdgeBetween(px, py, x, y) is null)
                {
                    canvas.MarkEdge(px, py, x, y, GenEdge.Open);
                    opened = GenEdge.Open;
                }

                if (shortcutWidth > 1)
                {
                    WidenCorridorStep(canvas, path, i, shortcutWidth, corridor, shortcutRegion, opened, null);
                }
            }

            (int X, int Y) prev = path[^2];
            (int X, int Y) dest = path[^1];
            GenEdge thresholdEdge = edgeKind switch
            {
                "one_way" => GenCanvas.OneWayEdge(prev, dest),
                "secret" => GenEdge.Secret,
                _ => GenEdge.Door,
            };
            JsonElement? thresholdFields = edgeKind == "door" ? doorFields : null;
            if (shortcutWidth > 1 && wideDoorsOpen && thresholdEdge == GenEdge.Door && !IsLockedDoorFields(thresholdFields))
            {
                thresholdEdge = GenEdge.Open;
                thresholdFields = null;
            }

            canvas.MarkEdge(prev.X, prev.Y, dest.X, dest.Y, thresholdEdge, thresholdFields);
            if (shortcutWidth > 1)
            {
                WidenCorridorStep(canvas, path, path.Count - 1, shortcutWidth, corridor, shortcutRegion, thresholdEdge, thresholdFields);
            }

            carved++;
        }
    }

    private static List<(int X, int Y)> DigShortcut(
        GenCanvas canvas,
        HashSet<(int X, int Y)> startCells,
        HashSet<(int X, int Y)> goalCells,
        int dig,
        bool solidOnly)
    {
        int size = canvas.Width * canvas.Height;
        long[] cost = new long[size];
        int[] previous = new int[size];
        Array.Fill(cost, long.MaxValue);
        Array.Fill(previous, -1);

        PriorityQueue<int, (long Cost, int Cell)> open = new();
        foreach ((int sx, int sy) in startCells.OrderBy(c => c.Y).ThenBy(c => c.X))
        {
            if (goalCells.Contains((sx, sy)))
            {
                continue;
            }

            int idx = (sy * canvas.Width) + sx;
            cost[idx] = 0;
            open.Enqueue(idx, (0, idx));
        }

        int reached = -1;
        while (open.TryDequeue(out int current, out (long Cost, int Cell) priority))
        {
            if (priority.Cost > cost[current])
            {
                continue;
            }

            int cx = current % canvas.Width;
            int cy = current / canvas.Width;
            if (goalCells.Contains((cx, cy)))
            {
                reached = current;
                break;
            }

            foreach ((int nx, int ny) in canvas.Orthogonal(cx, cy))
            {
                if (startCells.Contains((nx, ny)))
                {
                    continue;
                }

                bool nextIsGoal = goalCells.Contains((nx, ny));
                GenEdge? existingEdge = canvas.EdgeBetween(cx, cy, nx, ny);
                if (nextIsGoal)
                {
                    // Seal only an unmarked threshold into the destination region; never overwrite an existing door.
                    if (existingEdge is not null)
                    {
                        continue;
                    }
                }
                else
                {
                    bool nextSolid = canvas.TerrainAt(nx, ny).Solid;
                    if (nextSolid)
                    {
                        if (canvas.IsLocked(nx, ny))
                        {
                            continue;
                        }
                    }
                    else if (solidOnly)
                    {
                        continue;
                    }
                    else if (existingEdge == GenEdge.Wall || existingEdge == GenEdge.Door)
                    {
                        continue;
                    }
                }

                int next = (ny * canvas.Width) + nx;
                long stepCost = nextIsGoal
                    ? 1
                    : canvas.TerrainAt(nx, ny).Solid ? dig : (dig * 3L) + 1;
                long candidate = cost[current] + stepCost;
                if (candidate < cost[next])
                {
                    cost[next] = candidate;
                    previous[next] = current;
                    open.Enqueue(next, (candidate, next));
                }
            }
        }

        if (reached < 0)
        {
            return [];
        }

        List<(int X, int Y)> path = [];
        for (int cell = reached; cell != -1; cell = previous[cell])
        {
            path.Add((cell % canvas.Width, cell / canvas.Width));
        }

        path.Reverse();
        return path;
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

    internal static void Stamp(GenLayer run)
    {
        GenCanvas canvas = run.Canvas;
        JsonElement entries = run.Json.GetProperty("fragments");
        List<(IDefinition Fragment, long Weight)> choices = [];
        for (int i = 0; i < entries.GetArrayLength(); i++)
        {
            IDefinition fragment = run.Reference($"{run.Path}.fragments[{i}].fragment");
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
            IDefinition chosen = choices.First(choice => (draw -= choice.Weight) < 0).Fragment;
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

    private static bool FragmentFits(GenLayer run, List<string> rows, int left, int top)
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

    private static void Apply(GenLayer run, IDefinition fragment, List<string> rows, int left, int top, bool region)
    {
        GenCanvas canvas = run.Canvas;
        Dictionary<char, string> legend = fragment.Json.GetProperty("legend").EnumerateObject().ToDictionary(entry => entry.Name[0], entry => entry.Value.GetString()!);
        Dictionary<char, string> features = fragment.Json.TryGetProperty("features", out JsonElement named)
            ? named.EnumerateObject().ToDictionary(entry => entry.Name[0], entry => entry.Value.GetString()!)
            : [];
        Dictionary<char, JsonElement> cellFields = fragment.Json.TryGetProperty("cell_fields", out JsonElement cfEl)
            ? cfEl.EnumerateObject().ToDictionary(entry => entry.Name[0], entry => entry.Value.Clone())
            : [];
        List<(string Channel, Dictionary<char, long> Values)> channels = [];
        if (fragment.Json.TryGetProperty("channels", out JsonElement chEl))
        {
            foreach (JsonProperty ch in chEl.EnumerateObject())
            {
                Dictionary<char, long> map = [];
                foreach (JsonProperty gv in ch.Value.EnumerateObject())
                {
                    map[gv.Name[0]] = Fixed.From(gv.Value.GetDecimal());
                }

                channels.Add((ch.Name, map));
            }
        }

        List<string> tags = fragment.Json.TryGetProperty("tags", out JsonElement tagsEl)
            ? tagsEl.EnumerateArray().Select(t => t.GetString()!).ToList()
            : [];
        bool safeZone = fragment.Json.TryGetProperty("safe_zone", out JsonElement szEl) && szEl.ValueKind == JsonValueKind.True;
        string? ambientZone = fragment.Json.TryGetProperty("ambient_zone", out JsonElement azEl) && azEl.ValueKind == JsonValueKind.String
            ? azEl.GetString()
            : null;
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
                if (!terrain.Solid)
                {
                    if (region)
                    {
                        canvas.SetRegion(cx, cy, number);
                    }

                    if (safeZone)
                    {
                        canvas.SetChannel("safe_zone", cx, cy, Fixed.One);
                    }

                    foreach (string tag in tags)
                    {
                        canvas.SetChannel($"tag_{tag}", cx, cy, Fixed.One);
                    }

                    if (!string.IsNullOrWhiteSpace(ambientZone) && DefinitionIds.IsValid(ambientZone))
                    {
                        canvas.SetChannel($"ambient_{ambientZone}", cx, cy, Fixed.One);
                    }
                }

                foreach ((string chName, Dictionary<char, long> chMap) in channels)
                {
                    if (chMap.TryGetValue(glyph, out long val))
                    {
                        canvas.SetChannel(chName, cx, cy, val);
                    }
                }

                if (features.TryGetValue(glyph, out string? feature))
                {
                    JsonElement? cellField = cellFields.TryGetValue(glyph, out JsonElement cf) ? cf : null;
                    canvas.AddFeature(feature, cx, cy, cellField);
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

    internal static void Scatter(GenLayer run)
    {
        GenCanvas canvas = run.Canvas;
        GenTerrain? terrain = run.Has("terrain") ? run.Terrain("terrain") : null;
        string? feature = run.OptionalText("feature");
        JsonElement? fields = run.Json.TryGetProperty("fields", out JsonElement featureFields) ? featureFields : null;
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
                canvas.AddFeature(feature, x, y, fields);
            }
        }
    }

    internal static void Place(GenLayer run)
    {
        GenCanvas canvas = run.Canvas;
        string feature = run.Text("feature");
        int count = (int)decimal.Floor(run.Number("count", 1));
        bool best = run.OptionalText("pick") == "best";
        int spacing = run.Integer("spacing", 0);
        GenTerrain? terrain = run.Has("terrain") ? run.Terrain("terrain") : null;
        JsonElement? fields = run.Json.TryGetProperty("fields", out JsonElement featureFields) ? featureFields : null;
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

            canvas.AddFeature(feature, chosen.X, chosen.Y, fields);
        }
    }

    /// <summary>The cells "where" holds for, in row order; without it, the fallback's cells (every cell without one).</summary>
    private static List<(int X, int Y)> Cells(GenLayer run, Func<int, int, bool>? fallback)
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
