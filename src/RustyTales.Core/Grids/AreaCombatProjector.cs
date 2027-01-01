using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Grids;

namespace RustyTales.Core.Grids;

/// <summary>Where in a campaign area a contextual or in-place combat fight broke out.</summary>
public readonly record struct CombatAreaOrigin(
    string AreaId,
    int X,
    int Y,
    Facing Facing,
    int WorldOriginX = 0,
    int WorldOriginY = 0,
    bool InPlace = false,
    float CellSize = 1f);

/// <summary>An edge barrier between two adjacent tactical cells (thin wall, closed door, steep cliff, or one-way passage).</summary>
public readonly record struct BlockedEdge(bool BlocksMovement, bool BlocksSight);

/// <summary>Result of projecting a campaign area neighborhood onto a tactical combat field.</summary>
public sealed record ProjectedBattlefield(
    IReadOnlyDictionary<Cell, Terrain> Terrain,
    ResolvedTilemap? Tilemap,
    IReadOnlyDictionary<(Cell From, Cell To), BlockedEdge>? BlockedEdges = null,
    int WorldOriginX = 0,
    int WorldOriginY = 0,
    bool InPlace = false,
    float CellSize = 1f,
    float[,]? GroundHeights = null,
    IReadOnlyDictionary<Cell, float>? FloorHeights = null,
    IReadOnlyDictionary<Cell, IReadOnlyList<Cell>>? VerticalLinks = null,
    Func<Cell, Cell, bool>? CanSee3D = null)
{
    /// <summary>
    /// Maps a live world coordinate (<paramref name="worldX"/>, <paramref name="worldY"/>, <paramref name="worldZ"/>)
    /// to the local combat <see cref="Cell"/> whose walkable floor elevation is closest to <paramref name="worldZ"/> (#13375 R13375-9).
    /// </summary>
    public Cell CellForWorld(int worldX, int worldY, float worldZ)
    {
        int lx = worldX - WorldOriginX;
        int ly = worldY - WorldOriginY;
        if (FloorHeights is null || FloorHeights.Count == 0)
        {
            return new Cell(lx, ly, 0);
        }

        int bestFloor = 0;
        float bestDist = float.PositiveInfinity;
        for (int floor = 0; floor < 16; floor++)
        {
            Cell candidate = new(lx, ly, floor);
            if (!FloorHeights.TryGetValue(candidate, out float h))
            {
                if (floor > 0)
                {
                    break;
                }

                continue;
            }

            float dist = MathF.Abs(h - worldZ);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestFloor = floor;
            }
        }

        return new Cell(lx, ly, bestFloor);
    }
}

/// <summary>
/// Ultima IV-style contextual and Ultima VI-style in-place battlefield projector: translates the
/// local neighborhood of any campaign area (terrain heightfields + <c>continuous.surfaces</c> +
/// <c>.cubeobject</c> structures, 3D edge-wall / voxel <see cref="AreaMap"/>, or 2D overhead
/// <see cref="ResolvedTilemap"/>) onto a tactical <see cref="CombatField"/> while preserving
/// corridors, rooms, doorways, walls, water, rough ground, and elevation.
/// </summary>
public static class AreaCombatProjector
{
    public const string FromAreaLayout = "from_area";
    public const string InPlaceLayout = "in_place";

    /// <summary>
    /// Resolves whether a fight should run in-place directly on the live exploration world
    /// (Ultima VI style). Precedence: <c>options.layout</c> -> <c>encounter.layout</c> ->
    /// <c>campaign.combat_layout</c> / <c>campaign.combat_presentation</c> ->
    /// <c>combat.layout</c> / <c>combat.presentation</c>.
    /// </summary>
    public static bool UsesInPlaceLayout(
        Definition? campaign,
        Definition combat,
        Definition encounter,
        DynamicCombatOptions? options = null)
    {
        if (options?.Layout is string optLayout)
        {
            return optLayout == InPlaceLayout;
        }

        if (TryString(encounter.Json, "layout") is string encounterLayout)
        {
            return encounterLayout == InPlaceLayout;
        }

        // An encounter that explicitly authors its own terrain or tilemap keeps it unless it opts into in_place.
        if (encounter.Json.TryGetProperty("tilemap", out _) || encounter.Json.TryGetProperty("terrain", out _))
        {
            return false;
        }

        if (campaign is not null)
        {
            if (TryString(campaign.Json, "combat_layout") is string campaignLayout)
            {
                return campaignLayout == InPlaceLayout;
            }

            if (TryString(campaign.Json, "combat_presentation") == InPlaceLayout)
            {
                return true;
            }
        }

        if (TryString(combat.Json, "layout") is string combatLayout)
        {
            return combatLayout == InPlaceLayout;
        }

        return TryString(combat.Json, "presentation") == InPlaceLayout;
    }

    /// <summary>
    /// Resolves whether a fight should project its battlefield layout from the surrounding
    /// campaign area. Precedence: <c>options.layout</c> -> <c>encounter.layout</c> ->
    /// <c>campaign.combat_layout</c> -> <c>combat.layout</c> -> <c>"open"</c>.
    /// </summary>
    public static bool UsesAreaLayout(
        Definition? campaign,
        Definition combat,
        Definition encounter,
        DynamicCombatOptions? options = null)
    {
        if (options?.Layout is string optLayout)
        {
            return optLayout == FromAreaLayout;
        }

        if (TryString(encounter.Json, "layout") is string encounterLayout)
        {
            return encounterLayout == FromAreaLayout;
        }

        // An encounter that explicitly authors its own terrain or tilemap keeps it unless it opts into from_area.
        if (encounter.Json.TryGetProperty("tilemap", out _) || encounter.Json.TryGetProperty("terrain", out _))
        {
            return false;
        }

        if (campaign is not null && TryString(campaign.Json, "combat_layout") is string campaignLayout)
        {
            return campaignLayout == FromAreaLayout;
        }

        return TryString(combat.Json, "layout") == FromAreaLayout;
    }

    /// <summary>
    /// Projects a <paramref name="width"/> by <paramref name="height"/> live world window centered
    /// on (<paramref name="originX"/>, <paramref name="originY"/>) for Ultima VI-style in-place combat
    /// (#13375). Works identically in live Engine sessions and headless pure-C# CLI/test runs across
    /// terrain + <c>continuous.surfaces</c> + <c>.cubeobject</c> areas, voxel / edge-wall areas, and
    /// 2D tilemaps.
    /// </summary>
    public static ProjectedBattlefield ProjectInPlace(
        CampaignRunner runner,
        Definition area,
        AreaMap liveMap,
        int originX,
        int originY,
        int width,
        int height,
        int? fixedWorldOriginX = null,
        int? fixedWorldOriginY = null)
    {
        RuleSet rules = runner.Rules;

        // 1. 2D top-down tilemap areas.
        if (AutoTiler.IsTopDownView(area) && rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? areaTilemap))
        {
            int tmStartX = fixedWorldOriginX ?? ComputeWindowStart(originX, width, areaTilemap.Width);
            int tmStartY = fixedWorldOriginY ?? ComputeWindowStart(originY, height, areaTilemap.Height);
            ProjectedBattlefield sliced = ProjectTilemapSlice(
                areaTilemap,
                originX,
                originY,
                width,
                height,
                runner.State.TileOverridesIn(area),
                tmStartX,
                tmStartY);
            Dictionary<Cell, Terrain> tmTerrain = new(sliced.Terrain);
            ApplyBlockingBoardObjects(runner, area, tmStartX, tmStartY, width, height, tmTerrain);
            return sliced with
            {
                Terrain = tmTerrain,
                WorldOriginX = tmStartX,
                WorldOriginY = tmStartY,
                InPlace = true,
                CellSize = 1f,
            };
        }

        // 2. Terrain heightfield areas (with continuous.surfaces + area.cube_objects[]).
        if (area.Json.TryGetProperty("terrain", out _))
        {
            return ProjectTerrainInPlace(runner, area, liveMap, originX, originY, width, height, fixedWorldOriginX, fixedWorldOriginY);
        }

        // 3. Voxel / 3D edge-wall dungeon areas (and plain grid areas).
        return ProjectVoxelsOrMapInPlace(runner, area, liveMap, originX, originY, width, height, fixedWorldOriginX, fixedWorldOriginY);
    }

    /// <summary>
    /// Samples the consistent walkable floor elevation (in Tales cells) at world (<paramref name="wx"/>, <paramref name="wz"/>)
    /// on story <paramref name="floor"/> using <paramref name="projected"/>'s multi-story <see cref="ProjectedBattlefield.FloorHeights"/>
    /// or <see cref="ProjectedBattlefield.GroundHeights"/> when in bounds, falling back to <paramref name="fallback"/> otherwise (#13375 R13375-5 &amp; R13375-9).
    /// </summary>
    public static float SampleWalkableFloor(
        ProjectedBattlefield? projected,
        float wx,
        float wz,
        Func<float, float, float> fallback,
        int floor = 0)
    {
        if (projected is { InPlace: true })
        {
            int lx = (int)MathF.Floor(wx) - projected.WorldOriginX;
            int ly = (int)MathF.Floor(wz) - projected.WorldOriginY;
            if (projected.FloorHeights is not null && projected.FloorHeights.TryGetValue(new Cell(lx, ly, floor), out float levelHeight))
            {
                return levelHeight;
            }

            if (floor == 0 && projected.GroundHeights is float[,] heights
                && lx >= 0 && ly >= 0 && lx < heights.GetLength(0) && ly < heights.GetLength(1))
            {
                return heights[lx, ly];
            }
        }

        return fallback(wx, wz);
    }

    private static int ComputeWindowStart(int origin, int windowSize, int areaExtent)
    {
        if (areaExtent >= windowSize)
        {
            return Math.Clamp(origin - (windowSize / 2), 0, areaExtent - windowSize);
        }

        return origin - (windowSize / 2);
    }

    private static ProjectedBattlefield ProjectTerrainInPlace(
        CampaignRunner runner,
        Definition area,
        AreaMap liveMap,
        int originX,
        int originY,
        int width,
        int height,
        int? fixedWorldOriginX,
        int? fixedWorldOriginY)
    {
        RuleSet rules = runner.Rules;
        AreaTerrain terrain = AreaTerrain.Of(rules, runner, area);
        float cellSize = (float)Math.Max(0.1, terrain.CellSize);
        int worldOriginX = fixedWorldOriginX ?? ComputeWindowStart(originX, width, terrain.Width);
        int worldOriginY = fixedWorldOriginY ?? ComputeWindowStart(originY, height, terrain.Height);

        ContinuousAreaConfig? continuous = ContinuousAreaConfig.IsContinuous(area)
            ? runner.Continuous.ConfigOf(area)
            : null;
        float stepHeight = continuous is not null ? (float)Math.Max(0.05, continuous.StepHeight) : 0.35f;
        float bodyHeight = continuous is not null ? (float)Math.Max(0.25, continuous.BodyHeight) : (float)(1.6 / cellSize);
        float eyeHeight = continuous is not null ? (float)Math.Max(0.2, continuous.EyeHeight) : Math.Min(bodyHeight * 0.85f, (float)(1.4 / cellSize));
        double maxSlopeDeg = continuous is not null ? Math.Clamp(continuous.MaxSlopeDegrees, 10.0, 85.0) : 50.0;
        float maxEdgeRise = (float)Math.Max(stepHeight, Math.Tan(maxSlopeDeg * (Math.PI / 180.0)));

        CubeObjectSampler cubeSampler = CubeObjectSampler.Build(
            area,
            rules,
            runner,
            terrain,
            worldOriginX,
            worldOriginX + width,
            worldOriginY,
            worldOriginY + height);

        Dictionary<Cell, Terrain> cells = [];
        Dictionary<(Cell From, Cell To), BlockedEdge> blockedEdges = [];
        Dictionary<Cell, float> floorHeights = [];
        Dictionary<Cell, List<Cell>> verticalLinkLists = [];
        float[,] groundHeights = new float[width, height];
        List<(float FloorZ, string? SurfaceId)>[,] columnLevels = new List<(float FloorZ, string? SurfaceId)>[width, height];
        Terrain borderWall = new('#', "Area Border", Passable: false, Cost: 1, BlocksSight: true, FromTilemap: false);
        Terrain structureWall = new('#', "Structure", Passable: false, Cost: 1, BlocksSight: true, FromTilemap: false);
        bool hasMultiStory = false;

        HashSet<(int X, int Y)> climbableColumns = [];
        if (area.Json.TryGetProperty("objects", out JsonElement areaObjects) && areaObjects.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement obj in areaObjects.EnumerateArray())
            {
                if (!obj.TryGetProperty("at", out JsonElement atEl) || atEl.ValueKind != JsonValueKind.Array || atEl.GetArrayLength() < 2)
                {
                    continue;
                }

                string id = obj.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString()! : "";
                string name = obj.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString()! : "";
                if (IsVerticalConnectorLabel(id) || IsVerticalConnectorLabel(name))
                {
                    climbableColumns.Add((atEl[0].GetInt32(), atEl[1].GetInt32()));
                }
            }
        }

        void AddVerticalLink(Cell a, Cell b)
        {
            if (!verticalLinkLists.TryGetValue(a, out List<Cell>? listA))
            {
                listA = [];
                verticalLinkLists[a] = listA;
            }

            if (!listA.Contains(b))
            {
                listA.Add(b);
            }

            if (!verticalLinkLists.TryGetValue(b, out List<Cell>? listB))
            {
                listB = [];
                verticalLinkLists[b] = listB;
            }

            if (!listB.Contains(a))
            {
                listB.Add(a);
            }
        }

        for (int ly = 0; ly < height; ly++)
        {
            int wyCell = worldOriginY + ly;
            float wyCenter = wyCell + 0.5f;
            for (int lx = 0; lx < width; lx++)
            {
                int wxCell = worldOriginX + lx;
                float wxCenter = wxCell + 0.5f;
                Cell baseLocal = new(lx, ly, 0);

                if (wxCell < 0 || wyCell < 0 || wxCell >= terrain.Width || wyCell >= terrain.Height)
                {
                    groundHeights[lx, ly] = 0f;
                    columnLevels[lx, ly] = [];
                    cells[baseLocal] = borderWall;
                    continue;
                }

                float groundZ = (float)terrain.GroundAt(wxCenter, wyCenter);
                List<(float FloorZ, string? SurfaceId)> levels = cubeSampler.HasSolidParts
                    ? cubeSampler.SampleColumnLevels(wxCenter, wyCenter, groundZ, stepHeight, bodyHeight)
                    : [(groundZ, null)];
                columnLevels[lx, ly] = levels;

                if (levels.Count == 0)
                {
                    groundHeights[lx, ly] = groundZ;
                    cells[baseLocal] = structureWall;
                    continue;
                }

                if (levels.Count > 1)
                {
                    hasMultiStory = true;
                }

                groundHeights[lx, ly] = levels[0].FloorZ;
                int gIdx = terrain.GroundIndexAt(wxCenter * terrain.CellSize, wyCenter * terrain.CellSize);
                string? groundId = gIdx >= 0 && gIdx < terrain.Grounds.Count ? terrain.Grounds[gIdx].Id : null;
                bool columnClimbable = climbableColumns.Contains((wxCell, wyCell));

                for (int f = 0; f < levels.Count; f++)
                {
                    Cell levelCell = new(lx, ly, f);
                    float floorZ = levels[f].FloorZ;
                    string? floorSurface = levels[f].SurfaceId;
                    floorHeights[levelCell] = floorZ;

                    if (IsVerticalConnectorLabel(floorSurface))
                    {
                        columnClimbable = true;
                    }

                    if (continuous is not null)
                    {
                        string? hitSurface = floorSurface ?? groundId;
                        ContinuousSurfaceRule? rule = continuous.ClassifySurface(
                            wxCenter,
                            wyCenter,
                            floorZ,
                            hitSurface,
                            r => ContinuousWorldDomain.SurfaceMatches(runner, area, r));

                        if (rule is not null)
                        {
                            if (!ContinuousWorldDomain.IsSurfacePassable(runner, area, rule))
                            {
                                cells[levelCell] = new Terrain('~', rule.Id, Passable: false, Cost: 1, BlocksSight: false, FromTilemap: false);
                                continue;
                            }

                            double speedScale = ContinuousWorldDomain.ResolveSurfaceSpeedScale(runner, area, rule);
                            if (speedScale > 0.0 && speedScale < 0.95)
                            {
                                int cost = Math.Clamp((int)Math.Round(1.0 / Math.Max(0.1, speedScale)), 2, 6);
                                cells[levelCell] = new Terrain(',', rule.Id, Passable: true, Cost: cost, BlocksSight: false, FromTilemap: false);
                            }
                        }
                    }
                }

                // Connect stacked stories in the same column when a ladder or vertical stair connector is present.
                if (columnClimbable && levels.Count > 1)
                {
                    for (int f = 0; f + 1 < levels.Count; f++)
                    {
                        AddVerticalLink(new Cell(lx, ly, f), new Cell(lx, ly, f + 1));
                    }
                }
            }
        }

        // Check edge blockers and cross-story stair/ramp links between orthogonal neighbors.
        float midClearOffset = Math.Max(stepHeight * 0.75f, 0.12f);
        float highClearOffset = Math.Min(Math.Max(midClearOffset + 0.05f, bodyHeight * 0.7f), eyeHeight);
        for (int ly = 0; ly < height; ly++)
        {
            for (int lx = 0; lx < width; lx++)
            {
                int wxA = worldOriginX + lx;
                int wyA = worldOriginY + ly;
                List<(float FloorZ, string? SurfaceId)> levelsA = columnLevels[lx, ly];

                void CompareNeighbor(int nx, int ny, Facing dirFromA)
                {
                    List<(float FloorZ, string? SurfaceId)> levelsB = columnLevels[nx, ny];
                    if (levelsA.Count <= 1 && levelsB.Count <= 1)
                    {
                        CheckTerrainEdge(
                            liveMap,
                            cubeSampler,
                            wxA,
                            wyA,
                            dirFromA,
                            new Cell(lx, ly, 0),
                            new Cell(nx, ny, 0),
                            groundHeights[lx, ly],
                            groundHeights[nx, ny],
                            maxEdgeRise,
                            midClearOffset,
                            highClearOffset,
                            eyeHeight,
                            blockedEdges);
                        return;
                    }

                    for (int fa = 0; fa < levelsA.Count; fa++)
                    {
                        Cell cellA = new(lx, ly, fa);
                        float hA = levelsA[fa].FloorZ;
                        for (int fb = 0; fb < levelsB.Count; fb++)
                        {
                            Cell cellB = new(nx, ny, fb);
                            float hB = levelsB[fb].FloorZ;
                            if (fa == fb)
                            {
                                CheckTerrainEdge(
                                    liveMap,
                                    cubeSampler,
                                    wxA,
                                    wyA,
                                    dirFromA,
                                    cellA,
                                    cellB,
                                    hA,
                                    hB,
                                    maxEdgeRise,
                                    midClearOffset,
                                    highClearOffset,
                                    eyeHeight,
                                    blockedEdges);
                            }
                            else if (MathF.Abs(hB - hA) <= maxEdgeRise)
                            {
                                // Staircase / ramp stepping cleanly across story indices (e.g. Floor 0 top stair <-> Floor 1 landing).
                                float ax = wxA + 0.5f;
                                float ay = wyA + 0.5f;
                                (int dx, int dy) = Facings.Step(dirFromA);
                                float bx = ax + dx;
                                float by = ay + dy;
                                float zHigh = MathF.Max(hA, hB);
                                bool blocked = cubeSampler.HasSolidParts
                                    && (cubeSampler.BlocksSegment(ax, ay, zHigh + midClearOffset, bx, by, zHigh + midClearOffset)
                                        || cubeSampler.BlocksSegment(ax, ay, zHigh + highClearOffset, bx, by, zHigh + highClearOffset));
                                if (!blocked)
                                {
                                    AddVerticalLink(cellA, cellB);
                                }
                            }
                        }
                    }
                }

                if (lx + 1 < width)
                {
                    CompareNeighbor(lx + 1, ly, Facing.East);
                }

                if (ly + 1 < height)
                {
                    CompareNeighbor(lx, ly + 1, Facing.South);
                }
            }
        }

        ApplyBlockingBoardObjects(runner, area, worldOriginX, worldOriginY, width, height, cells);

        IReadOnlyDictionary<Cell, IReadOnlyList<Cell>>? verticalLinks = verticalLinkLists.Count > 0
            ? verticalLinkLists.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<Cell>)kv.Value)
            : null;
        Func<Cell, Cell, bool>? canSee3D = hasMultiStory && cubeSampler.HasSolidParts
            ? (from, to) =>
            {
                if (from == to)
                {
                    return true;
                }

                if (!floorHeights.TryGetValue(from, out float hFrom) || !floorHeights.TryGetValue(to, out float hTo))
                {
                    return false;
                }

                float fx = worldOriginX + from.X + 0.5f;
                float fy = worldOriginY + from.Y + 0.5f;
                float tx = worldOriginX + to.X + 0.5f;
                float ty = worldOriginY + to.Y + 0.5f;
                return !cubeSampler.BlocksSegment(fx, fy, hFrom + eyeHeight, tx, ty, hTo + eyeHeight);
            }
            : null;

        return new ProjectedBattlefield(
            cells,
            Tilemap: null,
            BlockedEdges: blockedEdges.Count > 0 ? blockedEdges : null,
            WorldOriginX: worldOriginX,
            WorldOriginY: worldOriginY,
            InPlace: true,
            CellSize: cellSize,
            GroundHeights: groundHeights,
            FloorHeights: hasMultiStory ? floorHeights : null,
            VerticalLinks: verticalLinks,
            CanSee3D: canSee3D);
    }

    private static bool IsVerticalConnectorLabel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Contains("ladder", StringComparison.OrdinalIgnoreCase)
            || value.Contains("stair", StringComparison.OrdinalIgnoreCase);
    }

    private static void CheckTerrainEdge(
        AreaMap liveMap,
        CubeObjectSampler cubeSampler,
        int wxA,
        int wyA,
        Facing dirFromA,
        Cell a,
        Cell b,
        float hA,
        float hB,
        float maxEdgeRise,
        float midClearOffset,
        float highClearOffset,
        float eyeHeight,
        Dictionary<(Cell From, Cell To), BlockedEdge> blockedEdges)
    {
        bool blocksMoveAB = false;
        bool blocksMoveBA = false;
        bool blocksSight = false;

        if (liveMap.Contains(wxA, wyA))
        {
            Edge edge = liveMap.EdgeOf(wxA, wyA, dirFromA);
            ApplyMapEdge(edge, dirFromA, ref blocksMoveAB, ref blocksMoveBA, ref blocksSight);
        }

        float dz = MathF.Abs(hB - hA);
        if (dz > maxEdgeRise)
        {
            blocksMoveAB = true;
            blocksMoveBA = true;
            if (dz > eyeHeight)
            {
                blocksSight = true;
            }
        }

        if (cubeSampler.HasSolidParts)
        {
            float ax = wxA + 0.5f;
            float ay = wyA + 0.5f;
            (int dx, int dy) = Facings.Step(dirFromA);
            float bx = ax + dx;
            float by = ay + dy;
            float baseH = MathF.Max(hA, hB);
            if (!blocksMoveAB || !blocksMoveBA)
            {
                if (cubeSampler.BlocksSegment(ax, ay, baseH + midClearOffset, bx, by, baseH + midClearOffset)
                    || cubeSampler.BlocksSegment(ax, ay, baseH + highClearOffset, bx, by, baseH + highClearOffset))
                {
                    blocksMoveAB = true;
                    blocksMoveBA = true;
                }
            }

            if (!blocksSight && cubeSampler.BlocksSegment(ax, ay, hA + eyeHeight, bx, by, hB + eyeHeight))
            {
                blocksSight = true;
            }
        }

        RecordBlockedEdge(blockedEdges, a, b, blocksMoveAB, blocksMoveBA, blocksSight);
    }

    private static ProjectedBattlefield ProjectVoxelsOrMapInPlace(
        CampaignRunner runner,
        Definition area,
        AreaMap liveMap,
        int originX,
        int originY,
        int width,
        int height,
        int? fixedWorldOriginX,
        int? fixedWorldOriginY)
    {
        RuleSet rules = runner.Rules;
        bool hasVoxels = area.Json.TryGetProperty("voxels", out _);
        AreaVoxels? voxels = hasVoxels ? AreaVoxels.Read(rules, area, liveMap.Width, liveMap.Height) : null;
        float cellSize = voxels is not null ? (float)Math.Max(0.1, voxels.CellSize) : 1f;
        int worldOriginX = fixedWorldOriginX ?? ComputeWindowStart(originX, width, liveMap.Width);
        int worldOriginY = fixedWorldOriginY ?? ComputeWindowStart(originY, height, liveMap.Height);

        ContinuousAreaConfig? continuous = ContinuousAreaConfig.IsContinuous(area)
            ? runner.Continuous.ConfigOf(area)
            : null;
        float stepHeight = continuous is not null ? (float)Math.Max(0.05, continuous.StepHeight) : 0.45f;
        float bodyHeight = continuous is not null ? (float)Math.Max(0.25, continuous.BodyHeight) : (float)(1.6 / cellSize);
        float eyeHeight = continuous is not null ? (float)Math.Max(0.2, continuous.EyeHeight) : Math.Min(bodyHeight * 0.85f, (float)(1.4 / cellSize));

        CubeObjectSampler cubeSampler = CubeObjectStructures.HasStructures(area)
            ? CubeObjectSampler.Build(area, rules, runner, null, worldOriginX, worldOriginX + width, worldOriginY, worldOriginY + height)
            : CubeObjectSampler.Build(area, rules, runner, null, 0, -1, 0, -1);

        Dictionary<Cell, Terrain> cells = [];
        Dictionary<(Cell From, Cell To), BlockedEdge> blockedEdges = [];
        float[,] groundHeights = new float[width, height];
        Terrain borderWall = new('#', "Area Border", Passable: false, Cost: 1, BlocksSight: true, FromTilemap: false);
        Terrain solidVoxel = new('#', "Solid Wall", Passable: false, Cost: 1, BlocksSight: true, FromTilemap: false);
        Terrain structureWall = new('#', "Structure", Passable: false, Cost: 1, BlocksSight: true, FromTilemap: false);

        for (int ly = 0; ly < height; ly++)
        {
            int wy = worldOriginY + ly;
            for (int lx = 0; lx < width; lx++)
            {
                int wx = worldOriginX + lx;
                Cell local = new(lx, ly);

                if (!liveMap.Contains(wx, wy))
                {
                    groundHeights[lx, ly] = 0f;
                    cells[local] = borderWall;
                    continue;
                }

                float floorZ = voxels is not null ? voxels.GroundAt(wx + 0.5f, wy + 0.5f) : 0f;
                groundHeights[lx, ly] = floorZ;

                if (voxels is not null && voxels.At(wx, wy).Shape == VoxelShape.Solid)
                {
                    cells[local] = solidVoxel;
                    continue;
                }

                if (cubeSampler.HasSolidParts)
                {
                    if (!cubeSampler.SampleColumn(wx + 0.5f, wy + 0.5f, floorZ, stepHeight, bodyHeight, out float sampledZ, out _))
                    {
                        cells[local] = structureWall;
                        continue;
                    }

                    groundHeights[lx, ly] = sampledZ;
                }
            }
        }

        // Solid non-hanging voxel meshes in this window block their occupied cells.
        if (voxels is not null && voxels.Meshes.Count > 0)
        {
            foreach (VoxelPlacedMesh mesh in voxels.Meshes)
            {
                if (!mesh.Solid || mesh.Hangs)
                {
                    continue;
                }

                int mx = mesh.CellX ?? (mesh.Pos is (double px, _, _) ? (int)Math.Floor(px) : -1);
                int my = mesh.CellY ?? (mesh.Pos is (_, double py, _) ? (int)Math.Floor(py) : -1);
                int lx = mx - worldOriginX;
                int ly = my - worldOriginY;
                if (lx >= 0 && ly >= 0 && lx < width && ly < height)
                {
                    Cell local = new(lx, ly);
                    if (!cells.ContainsKey(local))
                    {
                        bool blocksSight = mesh.Collider.H >= 1.2;
                        cells[local] = new Terrain('#', mesh.Id, Passable: false, Cost: 1, BlocksSight: blocksSight, FromTilemap: false);
                    }
                }
            }
        }

        // Map edge blockers (walls, closed doors, secret doors, one-way edges), voxel height drops, and cubeobject wall edges.
        float midClearOffset = Math.Max(stepHeight * 0.75f, 0.12f);
        float highClearOffset = Math.Min(Math.Max(midClearOffset + 0.05f, bodyHeight * 0.7f), eyeHeight);
        for (int ly = 0; ly < height; ly++)
        {
            int wy = worldOriginY + ly;
            for (int lx = 0; lx < width; lx++)
            {
                int wx = worldOriginX + lx;
                if (!liveMap.Contains(wx, wy))
                {
                    continue;
                }

                Cell a = new(lx, ly);
                float hA = groundHeights[lx, ly];

                if (lx + 1 < width && liveMap.Contains(wx + 1, wy))
                {
                    Cell b = new(lx + 1, ly);
                    CheckVoxelOrMapEdge(liveMap, voxels, cubeSampler, wx, wy, Facing.East, a, b, hA, groundHeights[lx + 1, ly], stepHeight, midClearOffset, highClearOffset, eyeHeight, blockedEdges);
                }

                if (ly + 1 < height && liveMap.Contains(wx, wy + 1))
                {
                    Cell b = new(lx, ly + 1);
                    CheckVoxelOrMapEdge(liveMap, voxels, cubeSampler, wx, wy, Facing.South, a, b, hA, groundHeights[lx, ly + 1], stepHeight, midClearOffset, highClearOffset, eyeHeight, blockedEdges);
                }
            }
        }

        ApplyBlockingBoardObjects(runner, area, worldOriginX, worldOriginY, width, height, cells);

        return new ProjectedBattlefield(
            cells,
            Tilemap: null,
            BlockedEdges: blockedEdges.Count > 0 ? blockedEdges : null,
            WorldOriginX: worldOriginX,
            WorldOriginY: worldOriginY,
            InPlace: true,
            CellSize: cellSize,
            GroundHeights: groundHeights);
    }

    private static void CheckVoxelOrMapEdge(
        AreaMap liveMap,
        AreaVoxels? voxels,
        CubeObjectSampler cubeSampler,
        int wxA,
        int wyA,
        Facing dirFromA,
        Cell a,
        Cell b,
        float hA,
        float hB,
        float stepHeight,
        float midClearOffset,
        float highClearOffset,
        float eyeHeight,
        Dictionary<(Cell From, Cell To), BlockedEdge> blockedEdges)
    {
        bool blocksMoveAB = false;
        bool blocksMoveBA = false;
        bool blocksSight = false;

        Edge edge = liveMap.EdgeOf(wxA, wyA, dirFromA);
        ApplyMapEdge(edge, dirFromA, ref blocksMoveAB, ref blocksMoveBA, ref blocksSight);

        (int dx, int dy) = Facings.Step(dirFromA);
        if (voxels is not null && !blocksMoveAB && !blocksMoveBA)
        {
            VoxelProfile profA = voxels.At(wxA, wyA);
            VoxelProfile profB = voxels.At(wxA + dx, wyA + dy);
            // Measure height discontinuity right across the shared boundary so slopes seamlessly connect adjacent elevations.
            float edgeA = dirFromA == Facing.East
                ? (float)(profA.FloorAt(1.0, 0.5) / voxels.Resolution)
                : (float)(profA.FloorAt(0.5, 1.0) / voxels.Resolution);
            float edgeB = dirFromA == Facing.East
                ? (float)(profB.FloorAt(0.0, 0.5) / voxels.Resolution)
                : (float)(profB.FloorAt(0.5, 0.0) / voxels.Resolution);
            float edgeDiff = MathF.Abs(edgeB - edgeA);
            if (edgeDiff > stepHeight + 0.05f)
            {
                blocksMoveAB = true;
                blocksMoveBA = true;
                if (edgeDiff > eyeHeight)
                {
                    blocksSight = true;
                }
            }
        }

        if (cubeSampler.HasSolidParts)
        {
            float ax = wxA + 0.5f;
            float ay = wyA + 0.5f;
            float bx = ax + dx;
            float by = ay + dy;
            float baseH = MathF.Max(hA, hB);
            if (!blocksMoveAB || !blocksMoveBA)
            {
                if (cubeSampler.BlocksSegment(ax, ay, baseH + midClearOffset, bx, by, baseH + midClearOffset)
                    || cubeSampler.BlocksSegment(ax, ay, baseH + highClearOffset, bx, by, baseH + highClearOffset))
                {
                    blocksMoveAB = true;
                    blocksMoveBA = true;
                }
            }

            if (!blocksSight && cubeSampler.BlocksSegment(ax, ay, hA + eyeHeight, bx, by, hB + eyeHeight))
            {
                blocksSight = true;
            }
        }

        RecordBlockedEdge(blockedEdges, a, b, blocksMoveAB, blocksMoveBA, blocksSight);
    }

    private static void ApplyMapEdge(
        Edge edge,
        Facing dirFromA,
        ref bool blocksMoveAB,
        ref bool blocksMoveBA,
        ref bool blocksSight)
    {
        switch (edge)
        {
            case Edge.Open:
                return;
            case Edge.Wall:
            case Edge.Door:
            case Edge.Secret:
                blocksMoveAB = true;
                blocksMoveBA = true;
                blocksSight = true;
                return;
            case Edge.Illusory:
                blocksSight = true;
                return;
            case Edge.OneWayNorth:
                blocksMoveAB = dirFromA != Facing.North;
                blocksMoveBA = Facings.Turn(dirFromA, 2) != Facing.North;
                blocksSight = true;
                return;
            case Edge.OneWaySouth:
                blocksMoveAB = dirFromA != Facing.South;
                blocksMoveBA = Facings.Turn(dirFromA, 2) != Facing.South;
                blocksSight = true;
                return;
            case Edge.OneWayEast:
                blocksMoveAB = dirFromA != Facing.East;
                blocksMoveBA = Facings.Turn(dirFromA, 2) != Facing.East;
                blocksSight = true;
                return;
            case Edge.OneWayWest:
                blocksMoveAB = dirFromA != Facing.West;
                blocksMoveBA = Facings.Turn(dirFromA, 2) != Facing.West;
                blocksSight = true;
                return;
        }
    }

    private static void RecordBlockedEdge(
        Dictionary<(Cell From, Cell To), BlockedEdge> blockedEdges,
        Cell a,
        Cell b,
        bool blocksMoveAB,
        bool blocksMoveBA,
        bool blocksSight)
    {
        if (blocksMoveAB || blocksSight)
        {
            blockedEdges[(a, b)] = new BlockedEdge(blocksMoveAB, blocksSight);
        }

        if (blocksMoveBA || blocksSight)
        {
            blockedEdges[(b, a)] = new BlockedEdge(blocksMoveBA, blocksSight);
        }
    }

    private static void ApplyBlockingBoardObjects(
        CampaignRunner runner,
        Definition area,
        int worldOriginX,
        int worldOriginY,
        int width,
        int height,
        Dictionary<Cell, Terrain> cells)
    {
        foreach (BoardObject obj in runner.Board.AllInArea(area))
        {
            if (!obj.Blocking)
            {
                continue;
            }

            int objW = Math.Max(1, obj.Width);
            int objH = Math.Max(1, obj.Height);
            for (int dy = 0; dy < objH; dy++)
            {
                for (int dx = 0; dx < objW; dx++)
                {
                    int lx = obj.X + dx - worldOriginX;
                    int ly = obj.Y + dy - worldOriginY;
                    if (lx < 0 || ly < 0 || lx >= width || ly >= height)
                    {
                        continue;
                    }

                    Cell local = new(lx, ly);
                    if (!cells.ContainsKey(local))
                    {
                        cells[local] = new Terrain('#', obj.Name, Passable: false, Cost: 1, BlocksSight: false, FromTilemap: false);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Projects the local neighborhood of <paramref name="area"/> around (<paramref name="originX"/>, <paramref name="originY"/>)
    /// facing <paramref name="facing"/> onto a <paramref name="width"/> by <paramref name="height"/> combat field.
    /// </summary>
    public static ProjectedBattlefield Project(
        RuleSet rules,
        Definition area,
        AreaMap structuralMap,
        int originX,
        int originY,
        Facing facing,
        int width,
        int height,
        IReadOnlyDictionary<(int X, int Y), char>? tileOverrides = null)
    {
        if (AutoTiler.IsTopDownView(area) && rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? areaTilemap))
        {
            return ProjectTilemapSlice(areaTilemap, originX, originY, width, height, tileOverrides);
        }

        return ProjectDungeonArena(structuralMap, originX, originY, facing, width, height);
    }

    public static ProjectedBattlefield ProjectTilemapSlice(
        ResolvedTilemap source,
        int originX,
        int originY,
        int width,
        int height,
        IReadOnlyDictionary<(int X, int Y), char>? tileOverrides = null,
        int? fixedStartX = null,
        int? fixedStartY = null)
    {
        int startX = fixedStartX ?? (source.Width >= width
            ? Math.Clamp(originX - (width / 2), 0, source.Width - width)
            : originX - (width / 2));
        int startY = fixedStartY ?? (source.Height >= height
            ? Math.Clamp(originY - (height / 2), 0, source.Height - height)
            : originY - (height / 2));

        List<ResolvedTileLayer> layers = new(source.Layers.Count);
        Dictionary<Cell, Terrain> outOfBoundsTerrain = [];
        Terrain borderWall = new('#', "Area Border", Passable: false, Cost: 1, BlocksSight: true, FromTilemap: false);

        for (int layerIndex = 0; layerIndex < source.Layers.Count; layerIndex++)
        {
            ResolvedTileLayer srcLayer = source.Layers[layerIndex];
            ResolvedTile[,] cells = new ResolvedTile[width, height];
            List<string> rawRows = new(height);

            for (int y = 0; y < height; y++)
            {
                char[] rowChars = new char[width];
                int sy = startY + y;
                for (int x = 0; x < width; x++)
                {
                    int sx = startX + x;
                    if (sx >= 0 && sy >= 0 && sx < source.Width && sy < source.Height)
                    {
                        ResolvedTile tile;
                        if (tileOverrides is not null && tileOverrides.TryGetValue((sx, sy), out char ovGlyph))
                        {
                            tile = layerIndex == 0
                                ? source.ResolveOverrideTile(ovGlyph)
                                : new ResolvedTile(' ', -1, 0, null, Passable: true, Door: false);
                        }
                        else
                        {
                            tile = srcLayer.At(sx, sy);
                        }

                        cells[x, y] = tile;
                        rowChars[x] = tile.Glyph;
                    }
                    else
                    {
                        cells[x, y] = new ResolvedTile(' ', -1, 0, null, Passable: false, Door: false, MoveCost: 1, BlocksSight: true);
                        rowChars[x] = ' ';
                        if (layerIndex == 0)
                        {
                            outOfBoundsTerrain[new Cell(x, y)] = borderWall;
                        }
                    }
                }

                rawRows.Add(new string(rowChars));
            }

            layers.Add(new ResolvedTileLayer(width, height, rawRows, cells));
        }

        ResolvedTilemap sliced = new(source.Tileset, width, height, source.Zoom, layers);
        return new ProjectedBattlefield(outOfBoundsTerrain, sliced);
    }

    public static ProjectedBattlefield ProjectDungeonArena(
        AreaMap map,
        int originX,
        int originY,
        Facing facing,
        int width,
        int height)
    {
        Dictionary<Cell, Terrain> terrain = [];
        if (width < 5 || height < 4 || !map.Contains(originX, originY))
        {
            return new ProjectedBattlefield(terrain, Tilemap: null);
        }

        Terrain wall = new('#', "Dungeon Wall", Passable: false, Cost: 1, BlocksSight: true, FromTilemap: false);
        GridCell origin = new(originX, originY);
        (GridCell cellA, GridCell? cellB, Facing axisFacing) = SelectPair(map, origin, facing);

        Facing leftDir = Facings.Turn(axisFacing, -1);
        Facing rightDir = Facings.Turn(axisFacing, 1);
        int midX = width / 2;

        if (cellB is GridCell nextCell)
        {
            StampHorizontalWall(terrain, wall, map.EdgeOf(cellA.X, cellA.Y, leftDir), xStart: 0, xEndExclusive: midX, y: 0);
            StampHorizontalWall(terrain, wall, map.EdgeOf(cellA.X, cellA.Y, rightDir), xStart: 0, xEndExclusive: midX, y: height - 1);

            StampHorizontalWall(terrain, wall, map.EdgeOf(nextCell.X, nextCell.Y, leftDir), xStart: midX + 1, xEndExclusive: width, y: 0);
            StampHorizontalWall(terrain, wall, map.EdgeOf(nextCell.X, nextCell.Y, rightDir), xStart: midX + 1, xEndExclusive: width, y: height - 1);

            Edge shared = map.EdgeOf(cellA.X, cellA.Y, axisFacing);
            if (shared == Edge.Door)
            {
                int doorY = (height - 1) / 2;
                for (int y = 0; y < height; y++)
                {
                    if (y != doorY)
                    {
                        terrain[new Cell(midX, y)] = wall;
                    }
                }
            }
            else
            {
                if (map.EdgeOf(cellA.X, cellA.Y, leftDir) != Edge.Open || map.EdgeOf(nextCell.X, nextCell.Y, leftDir) != Edge.Open)
                {
                    terrain[new Cell(midX, 0)] = wall;
                }

                if (map.EdgeOf(cellA.X, cellA.Y, rightDir) != Edge.Open || map.EdgeOf(nextCell.X, nextCell.Y, rightDir) != Edge.Open)
                {
                    terrain[new Cell(midX, height - 1)] = wall;
                }
            }
        }
        else
        {
            // Single enclosed cell: project its side walls along top and bottom while keeping the center open for combat.
            StampHorizontalWall(terrain, wall, map.EdgeOf(cellA.X, cellA.Y, leftDir), xStart: 0, xEndExclusive: width, y: 0);
            StampHorizontalWall(terrain, wall, map.EdgeOf(cellA.X, cellA.Y, rightDir), xStart: 0, xEndExclusive: width, y: height - 1);
        }

        return new ProjectedBattlefield(terrain, Tilemap: null);
    }

    private static (GridCell A, GridCell? B, Facing Axis) SelectPair(AreaMap map, GridCell origin, Facing facing)
    {
        Facing back = Facings.Turn(facing, 2);
        Facing left = Facings.Turn(facing, -1);
        Facing right = Facings.Turn(facing, 1);

        GridCell? StepIfEdge(Facing dir, Edge wanted)
        {
            if (map.EdgeOf(origin.X, origin.Y, dir) != wanted)
            {
                return null;
            }

            (int dx, int dy) = Facings.Step(dir);
            GridCell next = new(origin.X + dx, origin.Y + dy);
            return map.Contains(next) ? next : null;
        }

        // Prioritize doorways directly ahead or just crossed behind the party so doorway chokepoints always shine.
        if (StepIfEdge(facing, Edge.Door) is GridCell aheadDoor)
        {
            return (origin, aheadDoor, facing);
        }

        if (StepIfEdge(back, Edge.Door) is GridCell behindDoor)
        {
            return (behindDoor, origin, facing);
        }

        if (StepIfEdge(facing, Edge.Open) is GridCell aheadOpen)
        {
            return (origin, aheadOpen, facing);
        }

        if (StepIfEdge(back, Edge.Open) is GridCell behindOpen)
        {
            return (behindOpen, origin, facing);
        }

        foreach (Facing side in new[] { left, right })
        {
            if (StepIfEdge(side, Edge.Door) is GridCell sideDoor)
            {
                return (origin, sideDoor, side);
            }
        }

        foreach (Facing side in new[] { left, right })
        {
            if (StepIfEdge(side, Edge.Open) is GridCell sideOpen)
            {
                return (origin, sideOpen, side);
            }
        }

        return (origin, null, facing);
    }

    private static void StampHorizontalWall(
        Dictionary<Cell, Terrain> terrain,
        Terrain wall,
        Edge edge,
        int xStart,
        int xEndExclusive,
        int y)
    {
        if (edge == Edge.Open)
        {
            return;
        }

        int doorX = edge == Edge.Door ? xStart + ((xEndExclusive - xStart) / 2) : -1;
        for (int x = xStart; x < xEndExclusive; x++)
        {
            if (x != doorX)
            {
                terrain[new Cell(x, y)] = wall;
            }
        }
    }

    private static string? TryString(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
