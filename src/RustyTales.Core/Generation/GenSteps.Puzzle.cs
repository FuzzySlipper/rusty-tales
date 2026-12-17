using System.Text.Json;
using RustyTales.Kernel.Generation;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Generation;

public static partial class GenSteps
{
    private sealed record PopulateEntry(
        int Index,
        string Feature,
        decimal Weight,
        decimal Cost,
        int Min,
        int? Max,
        int? MaxPerRegion,
        int Spacing,
        bool AvoidAdjacent,
        int Width,
        int Height,
        bool HasWhere,
        bool HasCellWeight,
        JsonElement? Fields);

    internal static void Populate(GenLayer run)
    {
        GenCanvas canvas = run.Canvas;
        string layerId = run.Text("id");
        decimal? budget = run.Has("budget") ? run.Number("budget", 0) : null;
        decimal? minBudget = run.Has("min_budget") ? run.Number("min_budget", 0) : null;
        int? maxTotalCount = run.Has("count") ? Math.Max(0, (int)decimal.Floor(run.Number("count", 0))) : null;
        int? maxPerRegion = run.Has("max_per_region") ? Math.Max(0, run.Integer("max_per_region", 0)) : null;
        int? maxTypes = run.Has("max_types") ? Math.Max(0, run.Integer("max_types", 0)) : null;
        int? maxTypesPerRegion = run.Has("max_types_per_region") ? Math.Max(0, run.Integer("max_types_per_region", 0)) : null;
        bool layerAvoidAdjacent = run.Flag("avoid_adjacent", false);
        bool strict = run.Flag("strict", true);

        JsonElement poolEl = run.Json.GetProperty("pool");
        List<PopulateEntry> pool = new(poolEl.GetArrayLength());
        for (int i = 0; i < poolEl.GetArrayLength(); i++)
        {
            JsonElement item = poolEl[i];
            string entryPath = $"{run.Path}.pool[{i}]";
            string feature = item.GetProperty("feature").GetString()!;
            decimal weight = item.TryGetProperty("weight", out _) ? run.Value("weight", $"{entryPath}.weight").Number : 1m;
            decimal cost = item.TryGetProperty("cost", out _) ? Math.Max(0m, run.Value("cost", $"{entryPath}.cost").Number) : 0m;
            int min = item.TryGetProperty("min", out _) ? Math.Max(0, (int)decimal.Floor(run.Value("min", $"{entryPath}.min").Number)) : 0;
            int? max = item.TryGetProperty("max", out _) ? Math.Max(0, (int)decimal.Floor(run.Value("max", $"{entryPath}.max").Number)) : null;
            int? entryMaxPerRegion = item.TryGetProperty("max_per_region", out JsonElement mprEl) ? Math.Max(0, mprEl.GetInt32()) : null;
            int spacing = item.TryGetProperty("spacing", out JsonElement spEl) ? Math.Max(0, spEl.GetInt32()) : 0;
            bool avoidAdjacent = item.TryGetProperty("avoid_adjacent", out JsonElement aaEl) && aaEl.GetBoolean();
            int fpW = 1, fpH = 1;
            if (item.TryGetProperty("footprint", out JsonElement fpEl) && fpEl.ValueKind == JsonValueKind.Array && fpEl.GetArrayLength() == 2)
            {
                fpW = Math.Max(1, fpEl[0].GetInt32());
                fpH = Math.Max(1, fpEl[1].GetInt32());
            }

            bool hasWhere = item.TryGetProperty("where", out _);
            bool hasCellWeight = item.TryGetProperty("cell_weight", out _);
            JsonElement? fields = item.TryGetProperty("fields", out JsonElement fEl) ? fEl : null;
            pool.Add(new PopulateEntry(i, feature, weight, cost, min, max, entryMaxPerRegion, spacing, avoidAdjacent, fpW, fpH, hasWhere, hasCellWeight, fields));
        }

        HashSet<(int X, int Y)> occupied = [];
        foreach (GenFeature existing in canvas.Features)
        {
            occupied.Add((existing.X, existing.Y));
        }

        HashSet<(int X, int Y)> layerPlacedCells = [];
        Dictionary<string, List<(int X, int Y, int W, int H)>> placedByKind = new(StringComparer.Ordinal);
        Dictionary<int, int> entryCounts = [];
        Dictionary<int, int> regionTotals = [];
        Dictionary<(int Region, string Feature), int> regionFeatureCounts = [];
        HashSet<string> chosenTypes = new(StringComparer.Ordinal);
        Dictionary<int, HashSet<string>> regionTypes = [];

        decimal spent = 0m;
        int placedTotal = 0;
        int drawSeq = 0;

        bool TryPlace(PopulateEntry entry, out string? failReason)
        {
            failReason = null;
            if (maxTotalCount is int cap && placedTotal >= cap)
            {
                failReason = $"layer count cap ({cap}) reached";
                return false;
            }

            if (budget is decimal maxB && spent + entry.Cost > maxB)
            {
                failReason = $"cost {entry.Cost} exceeds remaining budget ({maxB - spent})";
                return false;
            }

            int currentEntryCount = entryCounts.GetValueOrDefault(entry.Index);
            if (entry.Max is int entryCap && currentEntryCount >= entryCap)
            {
                failReason = $"entry max ({entryCap}) reached";
                return false;
            }

            if (maxTypes is int mt && !chosenTypes.Contains(entry.Feature) && chosenTypes.Count >= mt)
            {
                failReason = $"max_types ({mt}) reached";
                return false;
            }

            List<(int X, int Y, long Weight)> candidates = [];
            string entryWhereField = $"pool[{entry.Index}].where";
            string entryWeightField = $"pool[{entry.Index}].cell_weight";
            placedByKind.TryGetValue(entry.Feature, out List<(int X, int Y, int W, int H)>? sameKind);

            for (int y = 0; y <= canvas.Height - entry.Height; y++)
            {
                for (int x = 0; x <= canvas.Width - entry.Width; x++)
                {
                    bool fits = true;
                    for (int dy = 0; dy < entry.Height && fits; dy++)
                    {
                        for (int dx = 0; dx < entry.Width; dx++)
                        {
                            int cx = x + dx;
                            int cy = y + dy;
                            if (!canvas.Passable(cx, cy)
                                || occupied.Contains((cx, cy))
                                || (run.Has("where") && !run.ValueAt("where", cx, cy).Boolean)
                                || (entry.HasWhere && !run.ValueAt(entryWhereField, cx, cy).Boolean))
                            {
                                fits = false;
                                break;
                            }
                        }
                    }

                    if (!fits)
                    {
                        continue;
                    }

                    int region = canvas.RegionAt(x, y);
                    if (maxPerRegion is int mpr && regionTotals.GetValueOrDefault(region) >= mpr)
                    {
                        continue;
                    }

                    if (entry.MaxPerRegion is int empr && regionFeatureCounts.GetValueOrDefault((region, entry.Feature)) >= empr)
                    {
                        continue;
                    }

                    if (maxTypesPerRegion is int mtpr)
                    {
                        if (!regionTypes.TryGetValue(region, out HashSet<string>? rTypes))
                        {
                            rTypes = null;
                        }

                        if (rTypes is not null && !rTypes.Contains(entry.Feature) && rTypes.Count >= mtpr)
                        {
                            continue;
                        }
                    }

                    if (entry.Spacing > 0 && sameKind is not null)
                    {
                        bool tooClose = false;
                        foreach ((int ox, int oy, _, _) in sameKind)
                        {
                            if (Math.Max(Math.Abs(ox - x), Math.Abs(oy - y)) < entry.Spacing)
                            {
                                tooClose = true;
                                break;
                            }
                        }

                        if (tooClose)
                        {
                            continue;
                        }
                    }

                    if (entry.AvoidAdjacent && sameKind is not null && IsAdjacentToAny(x, y, entry.Width, entry.Height, sameKind))
                    {
                        continue;
                    }

                    if (layerAvoidAdjacent && IsAdjacentToCellSet(x, y, entry.Width, entry.Height, layerPlacedCells))
                    {
                        continue;
                    }

                    long cellWeight = entry.HasCellWeight
                        ? Fixed.From(run.ValueAt(entryWeightField, x, y).Number)
                        : Fixed.One;
                    if (cellWeight > 0)
                    {
                        candidates.Add((x, y, cellWeight));
                    }
                }
            }

            if (candidates.Count == 0)
            {
                failReason = "no valid cells satisfied placement constraints";
                return false;
            }

            long totalWeight = candidates.Sum(c => c.Weight);
            long draw = (long)run.Random.DrawWide($"cell.{drawSeq++}", (ulong)totalWeight);
            (int X, int Y, long Weight) chosen = candidates.First(c => (draw -= c.Weight) < 0);

            canvas.AddFeature(entry.Feature, chosen.X, chosen.Y, entry.Fields);
            for (int dy = 0; dy < entry.Height; dy++)
            {
                for (int dx = 0; dx < entry.Width; dx++)
                {
                    occupied.Add((chosen.X + dx, chosen.Y + dy));
                    layerPlacedCells.Add((chosen.X + dx, chosen.Y + dy));
                }
            }

            if (!placedByKind.TryGetValue(entry.Feature, out List<(int X, int Y, int W, int H)>? list))
            {
                list = [];
                placedByKind[entry.Feature] = list;
            }

            list.Add((chosen.X, chosen.Y, entry.Width, entry.Height));
            entryCounts[entry.Index] = currentEntryCount + 1;
            int chosenRegion = canvas.RegionAt(chosen.X, chosen.Y);
            regionTotals[chosenRegion] = regionTotals.GetValueOrDefault(chosenRegion) + 1;
            regionFeatureCounts[(chosenRegion, entry.Feature)] = regionFeatureCounts.GetValueOrDefault((chosenRegion, entry.Feature)) + 1;
            chosenTypes.Add(entry.Feature);
            if (!regionTypes.TryGetValue(chosenRegion, out HashSet<string>? regionSet))
            {
                regionSet = new HashSet<string>(StringComparer.Ordinal);
                regionTypes[chosenRegion] = regionSet;
            }

            regionSet.Add(entry.Feature);
            spent += entry.Cost;
            placedTotal++;
            return true;
        }

        // Phase 1: Satisfy required minimum counts in declared order.
        foreach (PopulateEntry entry in pool)
        {
            for (int placed = 0; placed < entry.Min; placed++)
            {
                if (!TryPlace(entry, out string? reason))
                {
                    if (strict)
                    {
                        run.Fail($"populate '{layerId}' could not place required {entry.Min} '{entry.Feature}' (placed {placed}): {reason}.");
                        return;
                    }

                    break;
                }
            }
        }

        // Phase 2: Weighted fill while budget and count permit.
        HashSet<int> exhausted = [];
        int poolDrawSeq = 0;
        while ((maxTotalCount is null || placedTotal < maxTotalCount.Value)
               && (budget is null || spent < budget.Value))
        {
            List<(PopulateEntry Entry, long Weight)> eligible = [];
            foreach (PopulateEntry entry in pool)
            {
                if (exhausted.Contains(entry.Index) || entry.Weight <= 0m)
                {
                    continue;
                }

                if (entry.Max is int cap && entryCounts.GetValueOrDefault(entry.Index) >= cap)
                {
                    continue;
                }

                if (budget is decimal maxB && spent + entry.Cost > maxB)
                {
                    continue;
                }

                if (maxTypes is int mt && !chosenTypes.Contains(entry.Feature) && chosenTypes.Count >= mt)
                {
                    continue;
                }

                // Prevent infinite zero-cost loops when neither count nor entry.Max caps placement.
                if (entry.Cost == 0m && maxTotalCount is null && entry.Max is null)
                {
                    continue;
                }

                long w = Fixed.From(entry.Weight);
                if (w > 0)
                {
                    eligible.Add((entry, w));
                }
            }

            if (eligible.Count == 0)
            {
                break;
            }

            long total = eligible.Sum(e => e.Weight);
            long pick = (long)run.Random.DrawWide($"pool.{poolDrawSeq++}", (ulong)total);
            PopulateEntry selected = eligible.First(e => (pick -= e.Weight) < 0).Entry;
            if (!TryPlace(selected, out _))
            {
                exhausted.Add(selected.Index);
            }
        }

        canvas.RecordBudget(layerId, spent);
        if (minBudget is decimal minB && spent < minB)
        {
            run.Fail($"populate '{layerId}' spent {spent}, below min_budget {minB}.");
        }
    }

    private static bool IsAdjacentToAny(int x, int y, int w, int h, List<(int X, int Y, int W, int H)> others)
    {
        foreach ((int ox, int oy, int ow, int oh) in others)
        {
            int dx = x + w <= ox ? ox - (x + w) + 1 : ox + ow <= x ? x - (ox + ow) + 1 : 0;
            int dy = y + h <= oy ? oy - (y + h) + 1 : oy + oh <= y ? y - (oy + oh) + 1 : 0;
            if (dx + dy <= 1)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAdjacentToCellSet(int x, int y, int w, int h, HashSet<(int X, int Y)> cells)
    {
        for (int dy = 0; dy < h; dy++)
        {
            for (int dx = 0; dx < w; dx++)
            {
                int cx = x + dx;
                int cy = y + dy;
                if (cells.Contains((cx + 1, cy))
                    || cells.Contains((cx - 1, cy))
                    || cells.Contains((cx, cy + 1))
                    || cells.Contains((cx, cy - 1)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static void RoomGrid(GenLayer run)
    {
        GenCanvas canvas = run.Canvas;
        int cols = Math.Max(1, (int)decimal.Floor(run.Number("cols", 2)));
        int rows = Math.Max(1, (int)decimal.Floor(run.Number("rows", 2)));
        int rw = Math.Max(2, run.Integer("room_width", 5));
        int rh = Math.Max(2, run.Integer("room_height", 4));
        GenTerrain floor = run.Terrain("terrain");
        GenTerrain wall = run.Has("wall") ? run.Terrain("wall") : canvas.Terrains[0];
        int maxRooms = cols * rows;
        int targetCount = Math.Clamp((int)decimal.Floor(run.Number("count", maxRooms)), 1, maxRooms);
        string startMode = run.OptionalText("start") ?? "center";
        long loopsChance = Fixed.From(run.Number("loops", 0));
        int doorWidth = Math.Clamp(run.Integer("door_width", 1), 1, Math.Min(rw, rh));
        bool markDoors = run.Flag("doors", true);
        JsonElement? doorFields = run.Json.TryGetProperty("door_fields", out JsonElement df) ? df : null;
        int lockedDoorCount = Math.Max(0, (int)decimal.Floor(run.Number("locked_doors", 0)));
        JsonElement? lockedDoorFields = run.Json.TryGetProperty("locked_door_fields", out JsonElement ldf) ? ldf : null;
        string roomFeature = run.OptionalText("room_feature") ?? "room";
        string startFeature = run.OptionalText("start_feature") ?? "entry";
        string exitFeature = run.OptionalText("exit_feature") ?? "exit";

        int neededW = 1 + (cols * (rw + 1));
        int neededH = 1 + (rows * (rh + 1));
        if (canvas.Width < neededW || canvas.Height < neededH)
        {
            run.Fail($"room_grid ({cols}x{rows} rooms of {rw}x{rh}) needs at least {neededW}x{neededH} cells, but canvas is {canvas.Width}x{canvas.Height}.");
            return;
        }

        for (int y = 0; y < canvas.Height; y++)
        {
            for (int x = 0; x < canvas.Width; x++)
            {
                canvas.SetTerrain(x, y, wall);
            }
        }

        (int C, int R) startRoom = startMode switch
        {
            "corner" => (0, 0),
            "random" => ((int)run.Random.Draw("start.c", (uint)cols), (int)run.Random.Draw("start.r", (uint)rows)),
            _ => (cols / 2, rows / 2),
        };

        HashSet<(int C, int R)> carved = [startRoom];
        List<((int C, int R) Parent, (int C, int R) Child)> treeEdges = [];
        Dictionary<(int C, int R), int> roomDepth = new() { [startRoom] = 0 };
        Dictionary<(int C, int R), int> childCount = new() { [startRoom] = 0 };

        int growStep = 0;
        while (carved.Count < targetCount)
        {
            List<((int C, int R) From, (int C, int R) To)> frontier = [];
            foreach ((int c, int r) in carved.OrderBy(p => p.R).ThenBy(p => p.C))
            {
                foreach ((int dc, int dr) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
                {
                    (int nc, int nr) = (c + dc, r + dr);
                    if (nc >= 0 && nc < cols && nr >= 0 && nr < rows && !carved.Contains((nc, nr)))
                    {
                        frontier.Add(((c, r), (nc, nr)));
                    }
                }
            }

            if (frontier.Count == 0)
            {
                break;
            }

            ((int C, int R) parent, (int C, int R) child) = frontier[(int)run.Random.Draw($"grow.{growStep++}", (uint)frontier.Count)];
            carved.Add(child);
            treeEdges.Add((parent, child));
            roomDepth[child] = roomDepth[parent] + 1;
            childCount[parent] = childCount.GetValueOrDefault(parent) + 1;
            childCount.TryAdd(child, 0);
        }

        // Choose locked branch doorways from farthest leaf rooms so they remain cut-edges.
        HashSet<(int C, int R)> lockedRooms = [];
        if (lockedDoorCount > 0 && treeEdges.Count > 0)
        {
            List<(int C, int R)> candidates = carved
                .Where(r => r != startRoom && childCount.GetValueOrDefault(r) == 0)
                .OrderByDescending(r => roomDepth[r])
                .ThenBy(r => r.R)
                .ThenBy(r => r.C)
                .ToList();
            if (candidates.Count < lockedDoorCount)
            {
                candidates.AddRange(carved
                    .Where(r => r != startRoom && !candidates.Contains(r))
                    .OrderByDescending(r => roomDepth[r])
                    .ThenBy(r => r.R)
                    .ThenBy(r => r.C));
            }

            foreach ((int C, int R) lockedRoom in candidates.Take(lockedDoorCount))
            {
                lockedRooms.Add(lockedRoom);
            }
        }

        // Optional extra loop connections between adjacent unlocked rooms.
        HashSet<((int C, int R), (int C, int R))> connectedPairs = [];
        foreach (((int C, int R) p, (int C, int R) ch) in treeEdges)
        {
            connectedPairs.Add(OrderedRoomPair(p, ch));
        }

        List<((int C, int R) A, (int C, int R) B)> loopEdges = [];
        if (loopsChance > 0)
        {
            int loopDraw = 0;
            foreach ((int c, int r) in carved.OrderBy(p => p.R).ThenBy(p => p.C))
            {
                foreach ((int dc, int dr) in new[] { (1, 0), (0, 1) })
                {
                    (int nc, int nr) = (c + dc, r + dr);
                    if (!carved.Contains((nc, nr)))
                    {
                        continue;
                    }

                    ((int C, int R) a, (int C, int R) b) = OrderedRoomPair((c, r), (nc, nr));
                    if (connectedPairs.Contains((a, b)) || lockedRooms.Contains(a) || lockedRooms.Contains(b))
                    {
                        continue;
                    }

                    if ((long)run.Random.Draw($"loop.{loopDraw++}", (uint)Fixed.One) < loopsChance)
                    {
                        connectedPairs.Add((a, b));
                        loopEdges.Add((a, b));
                    }
                }
            }
        }

        // Carve each room as its own region and record its wall-inclusive framing rectangle.
        foreach ((int c, int r) in carved.OrderBy(p => p.R).ThenBy(p => p.C))
        {
            int x0 = 1 + (c * (rw + 1));
            int y0 = 1 + (r * (rh + 1));
            canvas.AddRoom(x0 - 1, y0 - 1, rw + 2, rh + 2);
            int region = canvas.NewRegion();
            for (int dy = 0; dy < rh; dy++)
            {
                for (int dx = 0; dx < rw; dx++)
                {
                    canvas.SetTerrain(x0 + dx, y0 + dy, floor);
                    canvas.SetRegion(x0 + dx, y0 + dy, region);
                }
            }
        }

        void CarveDoorway((int C, int R) fromRoom, (int C, int R) toRoom, bool isLocked)
        {
            bool horizontal = fromRoom.R == toRoom.R;
            int minC = Math.Min(fromRoom.C, toRoom.C);
            int minR = Math.Min(fromRoom.R, toRoom.R);
            GenEdge thresholdEdge = (isLocked || markDoors) ? GenEdge.Door : GenEdge.Open;
            JsonElement? thresholdFields = isLocked ? lockedDoorFields ?? doorFields : doorFields;

            if (horizontal)
            {
                int wx = 1 + (minC * (rw + 1)) + rw;
                int wyStart = 1 + (minR * (rh + 1)) + ((rh - doorWidth) / 2);
                bool enteringEast = toRoom.C > fromRoom.C;
                for (int i = 0; i < doorWidth; i++)
                {
                    int wy = wyStart + i;
                    canvas.SetTerrain(wx, wy, floor);
                    if (enteringEast)
                    {
                        canvas.MarkEdge(wx - 1, wy, wx, wy, GenEdge.Open);
                        canvas.MarkEdge(wx, wy, wx + 1, wy, thresholdEdge, thresholdEdge == GenEdge.Door ? thresholdFields : null);
                    }
                    else
                    {
                        canvas.MarkEdge(wx, wy, wx + 1, wy, GenEdge.Open);
                        canvas.MarkEdge(wx - 1, wy, wx, wy, thresholdEdge, thresholdEdge == GenEdge.Door ? thresholdFields : null);
                    }
                }
            }
            else
            {
                int wy = 1 + (minR * (rh + 1)) + rh;
                int wxStart = 1 + (minC * (rw + 1)) + ((rw - doorWidth) / 2);
                bool enteringSouth = toRoom.R > fromRoom.R;
                for (int i = 0; i < doorWidth; i++)
                {
                    int wx = wxStart + i;
                    canvas.SetTerrain(wx, wy, floor);
                    if (enteringSouth)
                    {
                        canvas.MarkEdge(wx, wy - 1, wx, wy, GenEdge.Open);
                        canvas.MarkEdge(wx, wy, wx, wy + 1, thresholdEdge, thresholdEdge == GenEdge.Door ? thresholdFields : null);
                    }
                    else
                    {
                        canvas.MarkEdge(wx, wy, wx, wy + 1, GenEdge.Open);
                        canvas.MarkEdge(wx, wy - 1, wx, wy, thresholdEdge, thresholdEdge == GenEdge.Door ? thresholdFields : null);
                    }
                }
            }
        }

        foreach (((int C, int R) parent, (int C, int R) child) in treeEdges)
        {
            CarveDoorway(parent, child, lockedRooms.Contains(child));
        }

        foreach (((int C, int R) a, (int C, int R) b) in loopEdges)
        {
            CarveDoorway(a, b, isLocked: false);
        }

        // Pick exit room: farthest locked room if any locked doors exist, else farthest carved room.
        (int C, int R) exitRoom = (lockedRooms.Count > 0 ? lockedRooms : carved)
            .OrderByDescending(r => roomDepth[r])
            .ThenBy(r => r.R)
            .ThenBy(r => r.C)
            .First();

        foreach ((int c, int r) in carved.OrderBy(p => p.R).ThenBy(p => p.C))
        {
            int x0 = 1 + (c * (rw + 1));
            int y0 = 1 + (r * (rh + 1));
            canvas.AddFeature(roomFeature, x0, y0);
        }

        int sx0 = 1 + (startRoom.C * (rw + 1));
        int sy0 = 1 + (startRoom.R * (rh + 1));
        int startCx = sx0 + (rw / 2);
        int startCy = sy0 + (rh / 2);
        canvas.AddFeature(startFeature, startCx, startCy);

        int ex0 = 1 + (exitRoom.C * (rw + 1));
        int ey0 = 1 + (exitRoom.R * (rh + 1));
        int exitCx = ex0 + (rw / 2);
        int exitCy = ey0 + (rh / 2);
        if (exitRoom == startRoom)
        {
            exitCx = ex0 + rw - 1;
            exitCy = ey0 + rh - 1;
            if (exitCx == startCx && exitCy == startCy)
            {
                exitCx = ex0 + rw - 1;
                exitCy = ey0;
            }
        }

        canvas.AddFeature(exitFeature, exitCx, exitCy);
    }

    private static ((int C, int R), (int C, int R)) OrderedRoomPair((int C, int R) a, (int C, int R) b) =>
        a.R < b.R || (a.R == b.R && a.C <= b.C) ? (a, b) : (b, a);
}
