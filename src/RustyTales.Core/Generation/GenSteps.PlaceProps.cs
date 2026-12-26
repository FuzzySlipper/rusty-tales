using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Generation;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Generation;

public static partial class GenSteps
{
    private static readonly (int Dx, int Dy)[] CardinalDirs = [(0, -1), (1, 0), (0, 1), (-1, 0)];

    internal static void PlaceProps(GenLayer run)
    {
        GenCanvas canvas = run.Canvas;
        RuleSet? rules = run is LayerRun layerRun ? layerRun.Rules : null;
        if (rules is null)
        {
            return;
        }

        JsonElement propSetsEl = run.Json.GetProperty("prop_sets");
        List<Definition> sets = [];
        for (int i = 0; i < propSetsEl.GetArrayLength(); i++)
        {
            if (run.Reference($"{run.Path}.prop_sets[{i}]") is Definition setDef)
            {
                sets.Add(setDef);
            }
        }

        if (sets.Count == 0)
        {
            return;
        }

        Dictionary<string, PropSetEntry> catalog = PropSet.Compose(rules, sets);
        if (catalog.Count == 0)
        {
            return;
        }

        List<PropSetEntry> orderedEntries = catalog.Values
            .Where(e => e.Weight > 0)
            .OrderBy(e => e.Id, StringComparer.Ordinal)
            .ToList();
        if (orderedEntries.Count == 0)
        {
            return;
        }

        bool autoTags = run.Flag("auto_tags", true);
        bool includeUniversal = run.Flag("include_universal", true);
        bool avoidDoors = run.Flag("avoid_doors", true);
        int layerSpacing = Math.Max(0, run.Integer("spacing", 0));
        GenTerrain? terrainFilter = run.Has("terrain") ? run.Terrain("terrain") : null;

        HashSet<string> layerTags = new(StringComparer.Ordinal);
        if (run.Json.TryGetProperty("tags", out JsonElement tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement t in tagsEl.EnumerateArray())
            {
                layerTags.Add(t.GetString()!);
            }
        }

        HashSet<string> avoidFeatures = new(StringComparer.Ordinal);
        if (run.Json.TryGetProperty("avoid_features", out JsonElement afEl) && afEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement f in afEl.EnumerateArray())
            {
                avoidFeatures.Add(f.GetString()!);
            }
        }
        else
        {
            avoidFeatures.Add("entry");
            avoidFeatures.Add("exit");
        }

        List<string> avoidChannels = [];
        if (run.Json.TryGetProperty("avoid_channels", out JsonElement acEl) && acEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement c in acEl.EnumerateArray())
            {
                avoidChannels.Add(c.GetString()!);
            }
        }

        // Optional terrain_themes from emit.voxels act as passive room tags when auto_tags is enabled.
        Dictionary<string, string> terrainThemes = new(StringComparer.Ordinal);
        if (autoTags
            && run.Generator.Json.TryGetProperty("emit", out JsonElement emitEl)
            && emitEl.TryGetProperty("voxels", out JsonElement evEl)
            && evEl.TryGetProperty("terrain_themes", out JsonElement tthEl)
            && tthEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty p in tthEl.EnumerateObject())
            {
                terrainThemes[p.Name] = p.Value.GetString()!;
            }
        }

        List<string> tagChannels = autoTags
            ? canvas.Channels.Where(c => c.StartsWith("tag_", StringComparison.Ordinal) && c.Length > 4).ToList()
            : [];

        // Restore occupancy, reserved clearance margins, and effective spacing from all prior place_props layers.
        HashSet<(int X, int Y)> occupiedFloor = [];
        HashSet<(int X, int Y)> reservedClearance = [];
        HashSet<(int X, int Y)> occupiedCeiling = [];
        List<(int X, int Y, int Spacing, bool Ceiling)> placedPoints = [];
        Dictionary<int, int> countByRegion = [];

        foreach (GenPlacedProp existing in canvas.PlacedProps)
        {
            bool isCeiling = existing.Anchor == "ceiling";
            if (isCeiling)
            {
                occupiedCeiling.Add((existing.X, existing.Y));
            }
            else
            {
                MarkFootprintAndClearance(
                    occupiedFloor,
                    reservedClearance,
                    existing.X,
                    existing.Y,
                    existing.FootprintWidth,
                    existing.FootprintDepth,
                    existing.Turn,
                    existing.Clearance);
            }

            placedPoints.Add((existing.X, existing.Y, existing.Spacing, isCeiling));
        }

        HashSet<(int X, int Y)> blockedFeatureCells = [];
        foreach (GenFeature f in canvas.Features)
        {
            if (avoidFeatures.Contains(f.Kind))
            {
                blockedFeatureCells.Add((f.X, f.Y));
            }
        }

        bool IsBlockedByChannel(int x, int y)
        {
            for (int i = 0; i < avoidChannels.Count; i++)
            {
                if (canvas.ChannelAt(avoidChannels[i], x, y) > 0)
                {
                    return true;
                }
            }

            return false;
        }

        bool TouchesDoor(int x, int y)
        {
            for (int d = 0; d < 4; d++)
            {
                int nx = x + CardinalDirs[d].Dx;
                int ny = y + CardinalDirs[d].Dy;
                if (canvas.InBounds(nx, ny) && canvas.EdgeBetween(x, y, nx, ny) is GenEdge.Door or GenEdge.Secret)
                {
                    return true;
                }
            }

            return false;
        }

        bool IsSupportingWall(int x, int y, int dir)
        {
            int nx = x + CardinalDirs[dir].Dx;
            int ny = y + CardinalDirs[dir].Dy;
            if (!canvas.InBounds(nx, ny))
            {
                return true;
            }

            GenEdge? edge = canvas.EdgeBetween(x, y, nx, ny);
            if (edge is GenEdge.Door or GenEdge.Secret)
            {
                return false;
            }

            if (edge == GenEdge.Wall || !canvas.Passable(nx, ny))
            {
                return true;
            }

            if (canvas.RegionWalls && edge != GenEdge.Open && canvas.RegionAt(nx, ny) != canvas.RegionAt(x, y))
            {
                return true;
            }

            return false;
        }

        bool IsRockBehind(int x, int y, int dir)
        {
            int nx = x + CardinalDirs[dir].Dx;
            int ny = y + CardinalDirs[dir].Dy;
            return !canvas.InBounds(nx, ny) || !canvas.Passable(nx, ny);
        }

        // Gather eligible cells from layer filter.
        List<(int X, int Y)> eligibleCells = [];
        foreach ((int x, int y) in Cells(run, terrainFilter is null ? null : (cx, cy) => canvas.TerrainAt(cx, cy) == terrainFilter))
        {
            if (!canvas.Passable(x, y))
            {
                continue;
            }

            if (blockedFeatureCells.Contains((x, y)) || IsBlockedByChannel(x, y))
            {
                continue;
            }

            eligibleCells.Add((x, y));
        }

        if (eligibleCells.Count == 0)
        {
            return;
        }

        bool hasCount = run.Has("count");
        bool hasDensity = run.Has("density");
        int targetCount;
        if (hasCount)
        {
            targetCount = Math.Max(0, (int)decimal.Floor(run.Number("count", 0)));
        }
        else
        {
            decimal density = hasDensity ? Math.Clamp(run.Number("density", 0.10m), 0m, 1m) : 0.10m;
            targetCount = (int)Math.Round((double)(eligibleCells.Count * density), MidpointRounding.AwayFromZero);
            if (density > 0m && targetCount == 0)
            {
                targetCount = 1;
            }
        }

        if (targetCount == 0)
        {
            return;
        }

        int? maxPerRegion = run.Has("max_per_region")
            ? Math.Max(0, (int)decimal.Floor(run.Number("max_per_region", 0)))
            : null;

        // Precompute active tags per cell.
        Dictionary<(int X, int Y), HashSet<string>> cellTags = [];
        foreach ((int x, int y) in eligibleCells)
        {
            HashSet<string> tags = new(layerTags, StringComparer.Ordinal);
            if (autoTags)
            {
                for (int i = 0; i < tagChannels.Count; i++)
                {
                    if (canvas.ChannelAt(tagChannels[i], x, y) > 0)
                    {
                        tags.Add(tagChannels[i][4..]);
                    }
                }

                if (terrainThemes.TryGetValue(canvas.TerrainAt(x, y).Name, out string? themeTag))
                {
                    tags.Add(themeTag);
                }
            }

            cellTags[(x, y)] = tags;
        }

        // Shuffle eligible cells deterministically using the layer's random stream.
        using ITalesRandomStream stream = run.Random.Stream();
        List<(int X, int Y)> shuffled = [.. eligibleCells];
        for (int i = shuffled.Count - 1; i > 0; i--)
        {
            int j = (int)stream.NextBounded((uint)(i + 1));
            (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]);
        }

        int placedCount = 0;
        foreach ((int x, int y) in shuffled)
        {
            if (placedCount >= targetCount)
            {
                break;
            }

            int region = canvas.RegionAt(x, y);
            if (maxPerRegion is int cap && region > 0 && countByRegion.GetValueOrDefault(region) >= cap)
            {
                continue;
            }

            HashSet<string> activeTags = cellTags[(x, y)];
            bool doorTouch = avoidDoors && TouchesDoor(x, y);

            // Compute wall mask once for this cell: bits 0=N, 1=E, 2=S, 3=W.
            int wallMask = 0;
            int wallCount = 0;
            for (int d = 0; d < 4; d++)
            {
                if (IsSupportingWall(x, y, d))
                {
                    wallMask |= 1 << d;
                    wallCount++;
                }
            }

            bool isCorner =
                ((wallMask & 0b0011) == 0b0011) ||
                ((wallMask & 0b0110) == 0b0110) ||
                ((wallMask & 0b1100) == 0b1100) ||
                ((wallMask & 0b1001) == 0b1001);

            List<(PropSetEntry Entry, int Turn, double Yaw)> candidates = [];
            double totalWeight = 0;

            foreach (PropSetEntry entry in orderedEntries)
            {
                if (!TagMatches(entry, activeTags, includeUniversal))
                {
                    continue;
                }

                bool isCeiling = entry.Anchor == "ceiling";
                if (!isCeiling && doorTouch)
                {
                    continue;
                }

                if (isCeiling
                    ? occupiedCeiling.Contains((x, y))
                    : occupiedFloor.Contains((x, y)) || reservedClearance.Contains((x, y)))
                {
                    continue;
                }

                if (!AnchorMatches(entry.Anchor, wallCount, isCorner))
                {
                    continue;
                }

                int effectiveSpacing = Math.Max(layerSpacing, entry.Spacing);
                if (ViolatesSpacing(placedPoints, x, y, effectiveSpacing, isCeiling))
                {
                    continue;
                }

                if (!TryChooseFittingOrientation(
                    entry,
                    canvas,
                    x,
                    y,
                    wallMask,
                    region,
                    isCeiling,
                    occupiedFloor,
                    reservedClearance,
                    blockedFeatureCells,
                    avoidDoors ? TouchesDoor : null,
                    avoidChannels.Count > 0 ? IsBlockedByChannel : null,
                    stream,
                    IsRockBehind,
                    out int turn,
                    out double yaw))
                {
                    continue;
                }

                candidates.Add((entry, turn, yaw));
                totalWeight += entry.Weight;
            }

            if (candidates.Count == 0 || totalWeight <= 0)
            {
                continue;
            }

            double pick = (stream.NextBounded(1_000_000) / 1_000_000.0) * totalWeight;
            (PropSetEntry chosen, int chosenTurn, double chosenYaw) = candidates[^1];
            foreach ((PropSetEntry Entry, int Turn, double Yaw) cand in candidates)
            {
                pick -= cand.Entry.Weight;
                if (pick <= 0)
                {
                    chosen = cand.Entry;
                    chosenTurn = cand.Turn;
                    chosenYaw = cand.Yaw;
                    break;
                }
            }

            bool chosenCeiling = chosen.Anchor == "ceiling";
            int chosenEffectiveSpacing = Math.Max(layerSpacing, chosen.Spacing);
            if (chosenCeiling)
            {
                occupiedCeiling.Add((x, y));
            }
            else
            {
                MarkFootprintAndClearance(
                    occupiedFloor,
                    reservedClearance,
                    x,
                    y,
                    chosen.FootprintWidth,
                    chosen.FootprintDepth,
                    chosenTurn,
                    chosen.Clearance);
            }

            placedPoints.Add((x, y, chosenEffectiveSpacing, chosenCeiling));
            if (region > 0)
            {
                countByRegion[region] = countByRegion.GetValueOrDefault(region) + 1;
            }

            canvas.AddPlacedProp(new GenPlacedProp(
                chosen.SourceSetId,
                chosen.Id,
                x,
                y,
                chosenTurn,
                chosenYaw,
                chosenCeiling ? "ceiling" : "floor",
                chosen.FootprintWidth,
                chosen.FootprintDepth,
                chosenCeiling ? 0 : chosen.Clearance,
                chosenEffectiveSpacing));
            placedCount++;
        }
    }

    private static bool TagMatches(PropSetEntry entry, HashSet<string> activeTags, bool includeUniversal)
    {
        for (int i = 0; i < entry.Tags.Count; i++)
        {
            string tag = entry.Tags[i];
            if (activeTags.Contains(tag))
            {
                return true;
            }

            if (includeUniversal && string.Equals(tag, "universal", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool AnchorMatches(string anchor, int wallCount, bool isCorner) => anchor switch
    {
        "wall" => wallCount >= 1,
        "corner" => isCorner,
        "alcove" => wallCount >= 3,
        "ceiling" => true,
        _ => true, // "floor"
    };

    private static bool ViolatesSpacing(List<(int X, int Y, int Spacing, bool Ceiling)> placed, int x, int y, int spacing, bool ceiling)
    {
        for (int i = 0; i < placed.Count; i++)
        {
            (int px, int py, int otherSpacing, bool otherCeiling) = placed[i];
            if (otherCeiling != ceiling)
            {
                continue;
            }

            int minDist = Math.Max(spacing, otherSpacing);
            if (minDist > 0 && Math.Max(Math.Abs(px - x), Math.Abs(py - y)) < minDist)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryChooseFittingOrientation(
        PropSetEntry entry,
        GenCanvas canvas,
        int x,
        int y,
        int wallMask,
        int region,
        bool isCeiling,
        HashSet<(int X, int Y)> occupiedFloor,
        HashSet<(int X, int Y)> reservedClearance,
        HashSet<(int X, int Y)> blockedFeatureCells,
        Func<int, int, bool>? touchesDoor,
        Func<int, int, bool>? blockedByChannel,
        ITalesRandomStream stream,
        Func<int, int, int, bool> isRockBehind,
        out int chosenTurn,
        out double chosenYaw)
    {
        List<(int Turn, double Yaw)> options = [];

        if (entry.YawMode == "wall" && wallMask != 0)
        {
            // Alcove (3 walls): put back against the wall opposite the 1 open side.
            int openCount = 0;
            int openDir = -1;
            for (int d = 0; d < 4; d++)
            {
                if ((wallMask & (1 << d)) == 0)
                {
                    openCount++;
                    openDir = d;
                }
            }

            if (openCount == 1)
            {
                int back = (openDir + 2) & 3;
                options.Add((back, back * 90.0));
            }
            else
            {
                List<int> rockSides = [];
                List<int> allSides = [];
                for (int d = 0; d < 4; d++)
                {
                    if ((wallMask & (1 << d)) != 0)
                    {
                        allSides.Add(d);
                        if (isRockBehind(x, y, d))
                        {
                            rockSides.Add(d);
                        }
                    }
                }

                List<int> pool = rockSides.Count > 0 ? rockSides : allSides;
                for (int i = pool.Count - 1; i > 0; i--)
                {
                    int j = (int)stream.NextBounded((uint)(i + 1));
                    (pool[i], pool[j]) = (pool[j], pool[i]);
                }

                foreach (int side in pool)
                {
                    options.Add((side, side * 90.0));
                }
            }
        }
        else if (entry.YawMode == "any" && entry.Backing != PropBackingKind.Shapes)
        {
            double yaw = Math.Round(stream.NextBounded(3600) / 10.0, 1);
            int turn = ((int)Math.Round(yaw / 90.0)) & 3;
            options.Add((turn, yaw));
        }
        else
        {
            int[] turns = [0, 1, 2, 3];
            for (int i = turns.Length - 1; i > 0; i--)
            {
                int j = (int)stream.NextBounded((uint)(i + 1));
                (turns[i], turns[j]) = (turns[j], turns[i]);
            }

            foreach (int q in turns)
            {
                options.Add((q, q * 90.0));
            }
        }

        foreach ((int turn, double yaw) in options)
        {
            if (isCeiling || FootprintAndClearanceFit(
                canvas,
                x,
                y,
                entry.FootprintWidth,
                entry.FootprintDepth,
                turn,
                entry.Clearance,
                region,
                occupiedFloor,
                reservedClearance,
                blockedFeatureCells,
                touchesDoor,
                blockedByChannel))
            {
                chosenTurn = turn;
                chosenYaw = yaw;
                return true;
            }
        }

        chosenTurn = 0;
        chosenYaw = 0;
        return false;
    }

    /// <summary>
    /// Computes the exact cells covered by a <paramref name="fw"/>×<paramref name="fd"/> footprint
    /// rotated clockwise around its anchor cell (<paramref name="x"/>, <paramref name="y"/>)
    /// using the same pivot convention as <see cref="VoxelProps.Lay"/>.
    /// </summary>
    public static (int MinX, int MaxX, int MinY, int MaxY) RotatedFootprintBounds(int x, int y, int fw, int fd, int turn)
    {
        int minX = x;
        int maxX = x;
        int minY = y;
        int maxY = y;
        int t = turn & 3;
        for (int dy = 0; dy < fd; dy++)
        {
            for (int dx = 0; dx < fw; dx++)
            {
                (int rx, int ry) = t switch
                {
                    1 => (-dy, dx),
                    2 => (-dx, -dy),
                    3 => (dy, -dx),
                    _ => (dx, dy),
                };
                int cx = x + rx;
                int cy = y + ry;
                if (cx < minX) minX = cx;
                if (cx > maxX) maxX = cx;
                if (cy < minY) minY = cy;
                if (cy > maxY) maxY = cy;
            }
        }

        return (minX, maxX, minY, maxY);
    }

    private static void MarkFootprintAndClearance(
        HashSet<(int X, int Y)> occupiedFloor,
        HashSet<(int X, int Y)> reservedClearance,
        int x,
        int y,
        int fw,
        int fd,
        int turn,
        int clearance)
    {
        (int minX, int maxX, int minY, int maxY) = RotatedFootprintBounds(x, y, fw, fd, turn);
        for (int cy = minY; cy <= maxY; cy++)
        {
            for (int cx = minX; cx <= maxX; cx++)
            {
                occupiedFloor.Add((cx, cy));
            }
        }

        if (clearance > 0)
        {
            for (int cy = minY - clearance; cy <= maxY + clearance; cy++)
            {
                for (int cx = minX - clearance; cx <= maxX + clearance; cx++)
                {
                    if (cx >= minX && cx <= maxX && cy >= minY && cy <= maxY)
                    {
                        continue;
                    }

                    reservedClearance.Add((cx, cy));
                }
            }
        }
    }

    private static bool FootprintAndClearanceFit(
        GenCanvas canvas,
        int x,
        int y,
        int fw,
        int fd,
        int turn,
        int clearance,
        int region,
        HashSet<(int X, int Y)> occupiedFloor,
        HashSet<(int X, int Y)> reservedClearance,
        HashSet<(int X, int Y)> blockedFeatureCells,
        Func<int, int, bool>? touchesDoor,
        Func<int, int, bool>? blockedByChannel)
    {
        (int minX, int maxX, int minY, int maxY) = RotatedFootprintBounds(x, y, fw, fd, turn);
        for (int cy = minY; cy <= maxY; cy++)
        {
            for (int cx = minX; cx <= maxX; cx++)
            {
                if (!canvas.InBounds(cx, cy) || !canvas.Passable(cx, cy))
                {
                    return false;
                }

                if (region > 0 && canvas.RegionAt(cx, cy) != region)
                {
                    return false;
                }

                if (occupiedFloor.Contains((cx, cy)) || reservedClearance.Contains((cx, cy)) || blockedFeatureCells.Contains((cx, cy)))
                {
                    return false;
                }

                if (touchesDoor is not null && touchesDoor(cx, cy))
                {
                    return false;
                }

                if (blockedByChannel is not null && blockedByChannel(cx, cy))
                {
                    return false;
                }
            }
        }

        if (clearance > 0)
        {
            for (int cy = minY - clearance; cy <= maxY + clearance; cy++)
            {
                for (int cx = minX - clearance; cx <= maxX + clearance; cx++)
                {
                    if (cx >= minX && cx <= maxX && cy >= minY && cy <= maxY)
                    {
                        continue;
                    }

                    if (!canvas.InBounds(cx, cy) || !canvas.Passable(cx, cy) || occupiedFloor.Contains((cx, cy)))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }
}
