using System.Numerics;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;

namespace RustyTales.Presentation;

/// <summary>Generated geometry for one area: one mesh group per material slot.</summary>
public sealed record AreaGeometry(Vector3[] Positions, Vector3[] Normals, Vector2[] Uvs, uint[] Indices, IReadOnlyList<(uint Slot, uint Start, uint Count)> Groups);

/// <summary>Edge-wall geometry style for first-person map areas.</summary>
public enum AreaWallStyle
{
    /// <summary>Default thickened walls with inset slab sides and protruding corner posts.</summary>
    Slab,

    /// <summary>Thin zero-thickness cell-edge quads without slab sides or corner posts (ideal for alpha-clipped foliage/forest walls).</summary>
    SpriteQuads,
}

/// <summary>
/// Turns an area's edge-wall map into first-person geometry. Cell (x, y) is
/// the unit square from (x, 0, y) to (x + 1, 1, y + 1): X runs east, Z south
/// and Y up, so north is -Z as the Engine camera's zero yaw. By default
/// (<see cref="AreaWallStyle.Slab"/>), every wall, door or secret door on a
/// cell edge is extruded to thickness <c>2 * WallHalfThickness</c> (inset
/// <see cref="WallHalfThickness"/> into each adjacent cell), and grid vertices
/// touching any edge get matching square corner posts so outer corners,
/// doorway jambs and standalone edges form watertight solids from every angle.
/// With <see cref="AreaWallStyle.SpriteQuads"/>, edges emit single thin quads
/// directly on cell boundaries without slab sides or corner posts.
/// Each cell has a floor and a ceiling.
/// </summary>
public static class AreaMesh
{
    /// <summary>Half the thickness of a wall slab, in cells (full thickness is 1/8 of a cell).</summary>
    public const float WallHalfThickness = 0.0625f;

    /// <summary>Faces drawn with the wall set's wall/door material (and floors/ceilings unless <c>separateOpaqueFlats</c> is set).</summary>
    public const uint TexturedSlot = 0;

    /// <summary>Floors and ceilings a wall set has no frame for.</summary>
    public const uint PlainSlot = 1;

    /// <summary>Dark recessed shaft walls and bottom of active vertical pits.</summary>
    public const uint PitSlot = 2;

    /// <summary>Textured floor and ceiling faces separated onto an opaque material when walls use alpha-masking or double-sided sprite quads.</summary>
    public const uint FloorCeilingSlot = 3;

    /// <param name="frames">The wall set's frames by name; wall and door are always there.</param>
    public static AreaGeometry Build(
        AreaMap map,
        IReadOnlyDictionary<string, UvRect> frames,
        bool includeFloor = true,
        bool includeCeiling = true,
        IReadOnlySet<(int X, int Y)>? pitCells = null,
        AreaWallStyle wallStyle = AreaWallStyle.Slab,
        bool separateOpaqueFlats = false)
    {
        Builder textured = new();
        Builder plain = new();
        Builder pit = new();
        Builder? flats = separateOpaqueFlats ? new Builder() : null;
        UvRect wallFrame = frames["wall"];
        UvRect doorFrame = frames["door"];
        float h = WallHalfThickness;
        bool spriteQuads = wallStyle == AreaWallStyle.SpriteQuads;

        for (int y = 0; y < map.Height; y++)
        {
            for (int x = 0; x < map.Width; x++)
            {
                // PlayerMap keeps undiscovered secret edges as Secret (wall); found ones become Door.
                // One-way edges resolve per side: Door from the passable side, Wall from the blocked side.
                Edge north = AreaMap.EffectiveEdge(map.EdgeOf(x, y, Facing.North), Facing.North);
                Edge east = AreaMap.EffectiveEdge(map.EdgeOf(x, y, Facing.East), Facing.East);
                Edge south = AreaMap.EffectiveEdge(map.EdgeOf(x, y, Facing.South), Facing.South);
                Edge west = AreaMap.EffectiveEdge(map.EdgeOf(x, y, Facing.West), Facing.West);
                bool n = north != Edge.Open;
                bool e = east != Edge.Open;
                bool s = south != Edge.Open;
                bool w = west != Edge.Open;

                if (spriteQuads)
                {
                    // Emit zero-thickness quads right on cell boundaries with no slab sides or corner posts.
                    // Deduplicate symmetric shared interior edges (South/East own the shared boundary; North/West
                    // emit on outer borders or when the neighbour's opposite side differs, e.g. one-way edges).
                    if (n)
                    {
                        if (y == 0)
                        {
                            textured.Wall(x, y, Facing.North, 0, 1, 0, north == Edge.Door ? doorFrame : wallFrame);
                        }
                        else
                        {
                            Edge neighbourSouth = AreaMap.EffectiveEdge(map.EdgeOf(x, y - 1, Facing.South), Facing.South);
                            if (neighbourSouth == Edge.Open)
                            {
                                textured.Wall(x, y, Facing.North, 0, 1, 0, north == Edge.Door ? doorFrame : wallFrame);
                            }
                            else if ((neighbourSouth == Edge.Door) != (north == Edge.Door))
                            {
                                textured.Wall(x, y, Facing.North, 0, 1, 1e-4f, north == Edge.Door ? doorFrame : wallFrame);
                            }
                        }
                    }

                    if (e)
                    {
                        textured.Wall(x, y, Facing.East, 0, 1, 0, east == Edge.Door ? doorFrame : wallFrame);
                    }

                    if (s)
                    {
                        textured.Wall(x, y, Facing.South, 0, 1, 0, south == Edge.Door ? doorFrame : wallFrame);
                    }

                    if (w)
                    {
                        if (x == 0)
                        {
                            textured.Wall(x, y, Facing.West, 0, 1, 0, west == Edge.Door ? doorFrame : wallFrame);
                        }
                        else
                        {
                            Edge neighbourEast = AreaMap.EffectiveEdge(map.EdgeOf(x - 1, y, Facing.East), Facing.East);
                            if (neighbourEast == Edge.Open)
                            {
                                textured.Wall(x, y, Facing.West, 0, 1, 0, west == Edge.Door ? doorFrame : wallFrame);
                            }
                            else if ((neighbourEast == Edge.Door) != (west == Edge.Door))
                            {
                                textured.Wall(x, y, Facing.West, 0, 1, 1e-4f, west == Edge.Door ? doorFrame : wallFrame);
                            }
                        }
                    }
                }
                else
                {
                    if (n)
                    {
                        textured.Wall(x, y, Facing.North, w ? h : 0, e ? 1 - h : 1, h, north == Edge.Door ? doorFrame : wallFrame);
                    }

                    if (e)
                    {
                        textured.Wall(x, y, Facing.East, n ? h : 0, s ? 1 - h : 1, h, east == Edge.Door ? doorFrame : wallFrame);
                    }

                    if (s)
                    {
                        textured.Wall(x, y, Facing.South, e ? h : 0, w ? 1 - h : 1, h, south == Edge.Door ? doorFrame : wallFrame);
                    }

                    if (w)
                    {
                        textured.Wall(x, y, Facing.West, s ? h : 0, n ? 1 - h : 1, h, west == Edge.Door ? doorFrame : wallFrame);
                    }

                    // Protruding quarter-posts at open cell corners whose grid vertex touches a wall or door in a neighbour.
                    if (!n && !w && HasEdgeAtCorner(map, x, y))
                    {
                        textured.Wall(x, y, Facing.North, 0, h, h, wallFrame);
                        textured.Wall(x, y, Facing.West, 1 - h, 1, h, wallFrame);
                    }

                    if (!n && !e && HasEdgeAtCorner(map, x + 1, y))
                    {
                        textured.Wall(x, y, Facing.North, 1 - h, 1, h, wallFrame);
                        textured.Wall(x, y, Facing.East, 0, h, h, wallFrame);
                    }

                    if (!s && !e && HasEdgeAtCorner(map, x + 1, y + 1))
                    {
                        textured.Wall(x, y, Facing.South, 0, h, h, wallFrame);
                        textured.Wall(x, y, Facing.East, 1 - h, 1, h, wallFrame);
                    }

                    if (!s && !w && HasEdgeAtCorner(map, x, y + 1))
                    {
                        textured.Wall(x, y, Facing.South, 1 - h, 1, h, wallFrame);
                        textured.Wall(x, y, Facing.West, 0, h, h, wallFrame);
                    }
                }

                if (includeFloor)
                {
                    bool hasFloorFrame = frames.TryGetValue("floor", out UvRect floor);
                    Builder floorBuilder = hasFloorFrame ? (flats ?? textured) : plain;
                    if (pitCells is not null && pitCells.Contains((x, y)))
                    {
                        AddPitCell(floorBuilder, pit, x, y, 0f, floor);
                    }
                    else
                    {
                        floorBuilder.Flat(x, y, 0, Vector3.UnitY, floor);
                    }
                }

                if (includeCeiling)
                {
                    (frames.TryGetValue("ceiling", out UvRect ceiling) ? (flats ?? textured) : plain).Flat(x, y, 1, -Vector3.UnitY, ceiling);
                }
            }
        }

        return Builder.Join(textured, plain, pit, flats);
    }

    /// <summary>Whether any edge meeting grid vertex (<paramref name="vx"/>, <paramref name="vy"/>) is not open.</summary>
    private static bool HasEdgeAtCorner(AreaMap map, int vx, int vy)
    {
        if (vx > 0)
        {
            Edge westEdge = vy == map.Height ? map.EdgeOf(vx - 1, map.Height - 1, Facing.South) : map.EdgeOf(vx - 1, vy, Facing.North);
            if (westEdge != Edge.Open)
            {
                return true;
            }
        }

        if (vx < map.Width)
        {
            Edge eastEdge = vy == map.Height ? map.EdgeOf(vx, map.Height - 1, Facing.South) : map.EdgeOf(vx, vy, Facing.North);
            if (eastEdge != Edge.Open)
            {
                return true;
            }
        }

        if (vy > 0)
        {
            Edge northEdge = vx == map.Width ? map.EdgeOf(map.Width - 1, vy - 1, Facing.East) : map.EdgeOf(vx, vy - 1, Facing.West);
            if (northEdge != Edge.Open)
            {
                return true;
            }
        }

        if (vy < map.Height)
        {
            Edge southEdge = vx == map.Width ? map.EdgeOf(map.Width - 1, vy, Facing.East) : map.EdgeOf(vx, vy, Facing.West);
            if (southEdge != Edge.Open)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A flat field of <paramref name="width"/> by <paramref name="depth"/>
    /// cells from the origin, each textured with <paramref name="floor"/> or
    /// plain without one: the floor combat stands on.
    /// </summary>
    public static AreaGeometry Floor(int width, int depth, UvRect? floor)
    {
        Builder textured = new();
        Builder plain = new();
        for (int z = 0; z < depth; z++)
        {
            for (int x = 0; x < width; x++)
            {
                (floor is null ? plain : textured).Flat(x, z, 0, Vector3.UnitY, floor ?? default);
            }
        }

        return Builder.Join(textured, plain);
    }

    /// <summary>Builds a floor rim around an open pit cell plus a recessed dark vertical shaft.</summary>
    private static void AddPitCell(Builder floorBuilder, Builder pitBuilder, int x, int z, float floorY, UvRect floorUv)
    {
        const float rim = 0.16f;
        const float pitDepth = -0.85f;
        floorBuilder.FlatRect(x, x + 1, z, z + rim, floorY, Vector3.UnitY, floorUv);
        floorBuilder.FlatRect(x, x + 1, z + 1 - rim, z + 1, floorY, Vector3.UnitY, floorUv);
        floorBuilder.FlatRect(x, x + rim, z + rim, z + 1 - rim, floorY, Vector3.UnitY, floorUv);
        floorBuilder.FlatRect(x + 1 - rim, x + 1, z + rim, z + 1 - rim, floorY, Vector3.UnitY, floorUv);

        float px0 = x + rim;
        float px1 = x + 1 - rim;
        float pz0 = z + rim;
        float pz1 = z + 1 - rim;
        pitBuilder.VerticalQuad(px0, px1, pitDepth, floorY, pz0, Vector3.UnitZ, 0, 0, 1, 1);
        pitBuilder.VerticalQuad(px0, px1, pitDepth, floorY, pz1, -Vector3.UnitZ, 0, 0, 1, 1);
        pitBuilder.SideQuad(px0, pz0, pz1, pitDepth, floorY, Vector3.UnitX, 0, 0, 1, 1);
        pitBuilder.SideQuad(px1, pz0, pz1, pitDepth, floorY, -Vector3.UnitX, 0, 0, 1, 1);
        pitBuilder.FlatRect(px0, px1, pz0, pz1, pitDepth, Vector3.UnitY, default);
    }

    /// <summary>
    /// Builds a single batched multi-layer 2D tilemap mesh from a compiled
    /// <see cref="ResolvedTilemap"/>: ground layer 0 sits at y = 0 and each
    /// transparent overlay layer sits slightly above it (y = layer * 0.01f).
    /// </summary>
    public static AreaGeometry Tilemap(
        ResolvedTilemap tilemap,
        Definition sheetAsset,
        (int Width, int Height) sheetSize,
        IReadOnlySet<(int X, int Y)>? openedCells = null,
        IReadOnlySet<(int X, int Y)>? closedCells = null,
        IReadOnlyDictionary<char, int>? frameOverrides = null,
        IReadOnlySet<(int X, int Y)>? pitCells = null,
        IReadOnlySet<(int X, int Y)>? hiddenRoofCells = null,
        IReadOnlyDictionary<(int X, int Y), char>? tileOverrides = null) =>
        TilemapRegion(tilemap, sheetAsset, sheetSize, 0, 0, tilemap.Width, tilemap.Height, openedCells, closedCells, frameOverrides, pitCells, hiddenRoofCells, tileOverrides);

    /// <summary>
    /// Builds flat ground/overlay quads for the tilemap sub-rectangle <c>[minX, maxX) × [minY, maxY)</c>,
    /// used for chunked viewport streaming on large continuous tilemap worlds.
    /// </summary>
    public static AreaGeometry TilemapRegion(
        ResolvedTilemap tilemap,
        Definition sheetAsset,
        (int Width, int Height) sheetSize,
        int minX,
        int minY,
        int maxX,
        int maxY,
        IReadOnlySet<(int X, int Y)>? openedCells = null,
        IReadOnlySet<(int X, int Y)>? closedCells = null,
        IReadOnlyDictionary<char, int>? frameOverrides = null,
        IReadOnlySet<(int X, int Y)>? pitCells = null,
        IReadOnlySet<(int X, int Y)>? hiddenRoofCells = null,
        IReadOnlyDictionary<(int X, int Y), char>? tileOverrides = null)
    {
        int x0 = Math.Clamp(minX, 0, tilemap.Width);
        int x1 = Math.Clamp(maxX, x0, tilemap.Width);
        int z0 = Math.Clamp(minY, 0, tilemap.Height);
        int z1 = Math.Clamp(maxY, z0, tilemap.Height);
        Builder textured = new();
        Builder plain = new();
        Builder pit = new();
        TilesetDefinition ts = tilemap.Tileset;
        int fallbackFloorFrame = -1;
        if (openedCells is { Count: > 0 })
        {
            foreach (TileGlyph candidate in ts.Tiles.Values)
            {
                if (!candidate.Passable || candidate.Door)
                {
                    continue;
                }

                int? frameOption = candidate.Tile
                    ?? (candidate.Variants.Count > 0 ? candidate.Variants[0] : (int?)null)
                    ?? candidate.Autotile?.BaseFrame;
                if (frameOption is int floorTile)
                {
                    fallbackFloorFrame = floorTile;
                    break;
                }
            }
        }

        int fallbackWallFrame = -1;
        if (closedCells is { Count: > 0 })
        {
            foreach (TileGlyph candidate in ts.Tiles.Values)
            {
                if (candidate.Passable)
                {
                    continue;
                }

                int? frameOption = candidate.Tile
                    ?? (candidate.Variants.Count > 0 ? candidate.Variants[0] : (int?)null)
                    ?? candidate.Autotile?.BaseFrame;
                if (frameOption is int wallTile)
                {
                    fallbackWallFrame = wallTile;
                    break;
                }
            }
        }

        for (int layerIndex = 0; layerIndex < tilemap.Layers.Count; layerIndex++)
        {
            ResolvedTileLayer layer = tilemap.Layers[layerIndex];
            bool isRoofLayer = tilemap.RoofLayerIndex == layerIndex;
            float y = isRoofLayer ? layerIndex * 0.01f + 0.08f : layerIndex * 0.01f;
            for (int z = z0; z < z1; z++)
            {
                for (int x = x0; x < x1; x++)
                {
                    if (isRoofLayer && hiddenRoofCells is { Count: > 0 } && hiddenRoofCells.Contains((x, z)))
                    {
                        continue;
                    }

                    ResolvedTile resolved;
                    if (!isRoofLayer && tileOverrides is { Count: > 0 } && tileOverrides.TryGetValue((x, z), out char ovGlyph))
                    {
                        if (layerIndex > 0)
                        {
                            continue;
                        }

                        resolved = tilemap.ResolveOverrideTile(ovGlyph);
                    }
                    else
                    {
                        resolved = layer.At(x, z);
                    }

                    int frame = resolved.Frame;
                    if (frame < 0)
                    {
                        continue;
                    }

                    if (frameOverrides is not null
                        && frameOverrides.TryGetValue(resolved.Glyph, out int overrideFrame))
                    {
                        frame = overrideFrame;
                    }
                    else if (openedCells is { Count: > 0 }
                        && openedCells.Contains((x, z))
                        && ts.Tiles.TryGetValue(resolved.Glyph, out TileGlyph? openGlyph)
                        && !openGlyph.Passable)
                    {
                        if (layerIndex > 0 || fallbackFloorFrame < 0)
                        {
                            continue;
                        }

                        frame = fallbackFloorFrame;
                    }
                    else if (closedCells is { Count: > 0 }
                        && closedCells.Contains((x, z))
                        && ts.Tiles.TryGetValue(resolved.Glyph, out TileGlyph? closeGlyph)
                        && closeGlyph.Passable)
                    {
                        if (layerIndex == 0 && fallbackWallFrame >= 0)
                        {
                            frame = fallbackWallFrame;
                        }
                    }

                    int col = frame % ts.Columns;
                    int row = frame / ts.Columns;
                    UvRect uv = TextureSampling.Region(
                        sheetAsset,
                        col * ts.FrameWidth,
                        row * ts.FrameHeight,
                        ts.FrameWidth,
                        ts.FrameHeight,
                        sheetSize);
                    if (pitCells is not null && pitCells.Contains((x, z)))
                    {
                        if (layerIndex == 0)
                        {
                            AddPitCell(textured, pit, x, z, y, uv);
                        }
                    }
                    else
                    {
                        textured.Flat(x, z, y, Vector3.UnitY, uv);
                    }
                }
            }
        }

        return Builder.Join(textured, plain, pit);
    }

    /// <summary>
    /// Builds 1-cell-tall vertical 3D walls around opaque (<c>blocks_sight</c>) impassable tiles
    /// in a first-person tilemap area, facing adjacent open or sight-through tiles (so rivers and
    /// water remain flat on the ground while cliffs, castle walls, and dense forest extrude).
    /// </summary>
    public static AreaGeometry TilemapWalls(
        ResolvedTilemap tilemap,
        Definition sheetAsset,
        (int Width, int Height) sheetSize,
        IReadOnlyDictionary<string, UvRect>? wallSetFrames = null,
        IReadOnlySet<(int X, int Y)>? openedCells = null,
        IReadOnlySet<(int X, int Y)>? closedCells = null,
        IReadOnlyDictionary<char, int>? frameOverrides = null,
        IReadOnlyDictionary<char, bool>? passabilityOverrides = null) =>
        TilemapWallsRegion(tilemap, sheetAsset, sheetSize, 0, 0, tilemap.Width, tilemap.Height, wallSetFrames, openedCells, closedCells, frameOverrides, passabilityOverrides);

    /// <summary>Builds 1-cell-tall extruded 3D walls for opaque tiles within <c>[minX, maxX) × [minY, maxY)</c>.</summary>
    public static AreaGeometry TilemapWallsRegion(
        ResolvedTilemap tilemap,
        Definition sheetAsset,
        (int Width, int Height) sheetSize,
        int minX,
        int minY,
        int maxX,
        int maxY,
        IReadOnlyDictionary<string, UvRect>? wallSetFrames = null,
        IReadOnlySet<(int X, int Y)>? openedCells = null,
        IReadOnlySet<(int X, int Y)>? closedCells = null,
        IReadOnlyDictionary<char, int>? frameOverrides = null,
        IReadOnlyDictionary<char, bool>? passabilityOverrides = null)
    {
        int x0 = Math.Clamp(minX, 0, tilemap.Width);
        int x1 = Math.Clamp(maxX, x0, tilemap.Width);
        int z0 = Math.Clamp(minY, 0, tilemap.Height);
        int z1 = Math.Clamp(maxY, z0, tilemap.Height);
        Builder textured = new();
        Builder plain = new();
        TilesetDefinition ts = tilemap.Tileset;

        bool IsGlyphPassable(TileGlyph glyph)
        {
            return passabilityOverrides is not null
                && passabilityOverrides.TryGetValue(glyph.Glyph, out bool dynamicPassable)
                ? dynamicPassable
                : glyph.Passable;
        }

        bool IsOpaqueBlock(int cx, int cz)
        {
            if (cx < 0 || cz < 0 || cx >= tilemap.Width || cz >= tilemap.Height)
            {
                return false;
            }

            if (closedCells is { Count: > 0 } && closedCells.Contains((cx, cz)))
            {
                return true;
            }

            if (openedCells is { Count: > 0 } && openedCells.Contains((cx, cz)))
            {
                return false;
            }

            for (int layerIndex = 0; layerIndex < tilemap.Layers.Count; layerIndex++)
            {
                ResolvedTile cell = tilemap.Layers[layerIndex].At(cx, cz);
                if (cell.Frame >= 0
                    && ts.Tiles.TryGetValue(cell.Glyph, out TileGlyph? glyph)
                    && glyph.BlocksSight
                    && !IsGlyphPassable(glyph))
                {
                    return true;
                }
            }

            return false;
        }

        int TopOpaqueFrame(int cx, int cz)
        {
            for (int layerIndex = tilemap.Layers.Count - 1; layerIndex >= 0; layerIndex--)
            {
                ResolvedTile cell = tilemap.Layers[layerIndex].At(cx, cz);
                if (cell.Frame < 0 || !ts.Tiles.TryGetValue(cell.Glyph, out TileGlyph? glyph))
                {
                    continue;
                }

                if (glyph.BlocksSight && !IsGlyphPassable(glyph))
                {
                    return frameOverrides is not null && frameOverrides.TryGetValue(cell.Glyph, out int ov)
                        ? ov
                        : cell.Frame;
                }
            }

            // Fallback for closedCells overrides: pick first opaque wall tile frame.
            int? anyOpaque = null;
            foreach (TileGlyph glyph in ts.Tiles.Values)
            {
                if (!glyph.BlocksSight)
                {
                    continue;
                }

                int? frame = glyph.Tile ?? (glyph.Variants.Count > 0 ? glyph.Variants[0] : (int?)null) ?? glyph.Autotile?.BaseFrame;
                if (frame is not int f)
                {
                    continue;
                }

                if (!IsGlyphPassable(glyph))
                {
                    return f;
                }

                anyOpaque ??= f;
            }

            return anyOpaque ?? 0;
        }

        for (int z = z0; z < z1; z++)
        {
            for (int x = x0; x < x1; x++)
            {
                if (!IsOpaqueBlock(x, z))
                {
                    continue;
                }

                UvRect uv;
                if (wallSetFrames is not null)
                {
                    uv = tilemap.HasDoorTile(x, z) ? wallSetFrames["door"] : wallSetFrames["wall"];
                }
                else
                {
                    int frame = TopOpaqueFrame(x, z);
                    int col = frame % ts.Columns;
                    int row = frame / ts.Columns;
                    uv = TextureSampling.Region(
                        sheetAsset,
                        col * ts.FrameWidth,
                        row * ts.FrameHeight,
                        ts.FrameWidth,
                        ts.FrameHeight,
                        sheetSize);
                }

                if (!IsOpaqueBlock(x, z - 1))
                {
                    textured.VerticalQuad(x, x + 1, 0f, 1f, z, -Vector3.UnitZ, uv.U0, uv.V0, uv.U1, uv.V1);
                }

                if (!IsOpaqueBlock(x, z + 1))
                {
                    textured.VerticalQuad(x, x + 1, 0f, 1f, z + 1, Vector3.UnitZ, uv.U0, uv.V0, uv.U1, uv.V1);
                }

                if (!IsOpaqueBlock(x - 1, z))
                {
                    textured.SideQuad(x, z, z + 1, 0f, 1f, -Vector3.UnitX, uv.U0, uv.V0, uv.U1, uv.V1);
                }

                if (!IsOpaqueBlock(x + 1, z))
                {
                    textured.SideQuad(x + 1, z, z + 1, 0f, 1f, Vector3.UnitX, uv.U0, uv.V0, uv.U1, uv.V1);
                }

                textured.Flat(x, z, 1f, Vector3.UnitY, uv);
            }
        }

        return Builder.Join(textured, plain);
    }

    /// <summary>
    /// Builds a single batched plain-material shadow mask quad mesh covering every overhead cell
    /// not present in <paramref name="visibleCells"/> (out-of-radius or occluded by overhead LOS).
    /// </summary>
    public static AreaGeometry ShadowMask(
        int width,
        int height,
        float y,
        IReadOnlySet<(int X, int Y)> visibleCells) =>
        ShadowMaskRegion(width, height, y, visibleCells, 0, 0, width, height);

    /// <summary>Builds a shadow-mask mesh over the sub-rectangle <c>[minX, maxX) × [minY, maxY)</c> for viewport-culled overhead fog.</summary>
    public static AreaGeometry ShadowMaskRegion(
        int width,
        int height,
        float y,
        IReadOnlySet<(int X, int Y)> visibleCells,
        int minX,
        int minY,
        int maxX,
        int maxY)
    {
        int x0 = Math.Clamp(minX, 0, width);
        int x1 = Math.Clamp(maxX, x0, width);
        int z0 = Math.Clamp(minY, 0, height);
        int z1 = Math.Clamp(maxY, z0, height);
        Builder textured = new();
        Builder plain = new();
        for (int z = z0; z < z1; z++)
        {
            for (int x = x0; x < x1; x++)
            {
                if (!visibleCells.Contains((x, z)))
                {
                    plain.Flat(x, z, y, Vector3.UnitY, default);
                }
            }
        }

        return Builder.Join(textured, plain);
    }

    /// <summary>
    /// Low perimeter walls framing a top-down orthographic tactical chamber:
    /// a full-height north wall (showing the dungeon wall stonework) plus low
    /// west and east rim walls with dark stone top caps so the room reads like
    /// a Gold Box / SKALD chamber without hiding front-row figures.
    /// </summary>
    public static AreaGeometry TacticalRoomWalls(int width, int depth, UvRect? wall, UvRect? cap, IReadOnlyList<Cell>? interiorWalls = null)
    {
        Builder textured = new();
        Builder plain = new();
        Builder wallTarget = wall is null ? plain : textured;
        Builder capTarget = cap is null ? plain : textured;
        UvRect wallUv = wall ?? default;
        UvRect capUv = cap ?? default;
        const float northHeight = 1.0f;
        const float sideHeight = 0.45f;
        const float rim = 0.35f;

        // North wall face (+Z) and top cap (+Y)
        for (int x = 0; x < width; x++)
        {
            wallTarget.VerticalQuad(x, x + 1, 0, northHeight, 0f, Vector3.UnitZ, wallUv.U0, wallUv.V0, wallUv.U1, wallUv.V1);
            capTarget.FlatRect(x, x + 1, -rim, 0f, northHeight, Vector3.UnitY, capUv);
        }

        // Corner caps at NW and NE, plus vertical stonework risers down to the side walls so no corner notch shows.
        capTarget.FlatRect(-rim, 0f, -rim, 0f, northHeight, Vector3.UnitY, capUv);
        capTarget.FlatRect(width, width + rim, -rim, 0f, northHeight, Vector3.UnitY, capUv);
        float uRim = wallUv.U0 + ((wallUv.U1 - wallUv.U0) * rim);
        float vRiserBottom = wallUv.V0 + ((wallUv.V1 - wallUv.V0) * (1f - sideHeight));
        wallTarget.VerticalQuad(-rim, 0f, sideHeight, northHeight, 0f, Vector3.UnitZ, wallUv.U0, wallUv.V0, uRim, vRiserBottom);
        wallTarget.VerticalQuad(width, width + rim, sideHeight, northHeight, 0f, Vector3.UnitZ, wallUv.U0, wallUv.V0, uRim, vRiserBottom);

        // West and east low side walls (inward face + top cap)
        float vSideTop = wallUv.V0 + ((wallUv.V1 - wallUv.V0) * (1f - sideHeight));
        for (int z = 0; z < depth; z++)
        {
            wallTarget.SideQuad(0f, z, z + 1, 0f, sideHeight, Vector3.UnitX, wallUv.U0, vSideTop, wallUv.U1, wallUv.V1);
            wallTarget.SideQuad(width, z, z + 1, 0f, sideHeight, -Vector3.UnitX, wallUv.U0, vSideTop, wallUv.U1, wallUv.V1);
            capTarget.FlatRect(-rim, 0f, z, z + 1, sideHeight, Vector3.UnitY, capUv);
            capTarget.FlatRect(width, width + rim, z, z + 1, sideHeight, Vector3.UnitY, capUv);
        }

        // Interior dungeon stone walls (projected corridors/doorways or sight-blocking stone walls without a custom sprite).
        if (interiorWalls is { Count: > 0 })
        {
            const float blockHeight = 0.72f;
            float vBlockTop = wallUv.V0 + ((wallUv.V1 - wallUv.V0) * (1f - blockHeight));
            HashSet<Cell> wallSet = [.. interiorWalls];
            foreach (Cell cell in interiorWalls)
            {
                capTarget.FlatRect(cell.X, cell.X + 1, cell.Y, cell.Y + 1, blockHeight, Vector3.UnitY, capUv);
                if (!wallSet.Contains(new Cell(cell.X, cell.Y + 1)))
                {
                    wallTarget.VerticalQuad(cell.X, cell.X + 1, 0f, blockHeight, cell.Y + 1, Vector3.UnitZ, wallUv.U0, vBlockTop, wallUv.U1, wallUv.V1);
                }

                if (!wallSet.Contains(new Cell(cell.X, cell.Y - 1)))
                {
                    wallTarget.VerticalQuad(cell.X, cell.X + 1, 0f, blockHeight, cell.Y, -Vector3.UnitZ, wallUv.U0, vBlockTop, wallUv.U1, wallUv.V1);
                }

                if (!wallSet.Contains(new Cell(cell.X - 1, cell.Y)))
                {
                    wallTarget.SideQuad(cell.X, cell.Y, cell.Y + 1, 0f, blockHeight, -Vector3.UnitX, wallUv.U0, vBlockTop, wallUv.U1, wallUv.V1);
                }

                if (!wallSet.Contains(new Cell(cell.X + 1, cell.Y)))
                {
                    wallTarget.SideQuad(cell.X + 1, cell.Y, cell.Y + 1, 0f, blockHeight, Vector3.UnitX, wallUv.U0, vBlockTop, wallUv.U1, wallUv.V1);
                }
            }
        }

        return Builder.Join(textured, plain);
    }

    /// <summary>
    /// A vertical stage backdrop quad at <paramref name="z"/> facing +Z, either
    /// tiled cell-by-cell (for dungeon wall sets) or stretched across one full
    /// scene picture for first-person and side-view combat modes.
    /// </summary>
    public static AreaGeometry BackdropWall(int width, float height, float z, UvRect? frame, bool tileHorizontally)
    {
        Builder textured = new();
        Builder plain = new();
        Builder target = frame is null ? plain : textured;
        UvRect uv = frame ?? default;
        if (tileHorizontally)
        {
            int rows = Math.Max(1, (int)MathF.Ceiling(height));
            for (int row = 0; row < rows; row++)
            {
                float y0 = row;
                float y1 = MathF.Min(height, row + 1f);
                float vTop = uv.V0 + ((uv.V1 - uv.V0) * (1f - (y1 - y0)));
                for (int x = 0; x < width; x++)
                {
                    target.VerticalQuad(x, x + 1, y0, y1, z, Vector3.UnitZ, uv.U0, vTop, uv.U1, uv.V1);
                }
            }
        }
        else
        {
            target.VerticalQuad(0, width, 0, height, z, Vector3.UnitZ, uv.U0, uv.V0, uv.U1, uv.V1);
        }

        return Builder.Join(textured, plain);
    }

    private sealed class Builder
    {
        public List<Vector3> Positions { get; } = [];

        public List<Vector3> Normals { get; } = [];

        public List<Vector2> Uvs { get; } = [];

        public List<uint> Indices { get; } = [];

        /// <summary>
        /// A wall segment on one side of a cell, inset <paramref name="inset"/> into the cell and spanning
        /// <paramref name="startT"/>..<paramref name="endT"/> from left to right as seen facing that side.
        /// </summary>
        public void Wall(int x, int y, Facing side, float startT, float endT, float inset, UvRect frame)
        {
            (Vector2 left, Vector2 right, Vector3 normal) = side switch
            {
                Facing.North => (new Vector2(x + startT, y + inset), new Vector2(x + endT, y + inset), Vector3.UnitZ),
                Facing.East => (new Vector2(x + 1 - inset, y + startT), new Vector2(x + 1 - inset, y + endT), -Vector3.UnitX),
                Facing.South => (new Vector2(x + 1 - startT, y + 1 - inset), new Vector2(x + 1 - endT, y + 1 - inset), -Vector3.UnitZ),
                _ => (new Vector2(x + inset, y + 1 - startT), new Vector2(x + inset, y + 1 - endT), Vector3.UnitX),
            };
            float u0 = frame.U0 + ((frame.U1 - frame.U0) * startT);
            float u1 = frame.U0 + ((frame.U1 - frame.U0) * endT);
            Quad(
                [new(left.X, 1, left.Y), new(right.X, 1, right.Y), new(right.X, 0, right.Y), new(left.X, 0, left.Y)],
                [new(u0, frame.V0), new(u1, frame.V0), new(u1, frame.V1), new(u0, frame.V1)],
                normal);
        }

        /// <summary>A floor (facing up) or ceiling (facing down) over the whole cell.</summary>
        public void Flat(int x, int y, float height, Vector3 normal, UvRect frame) => FlatRect(x, x + 1, y, y + 1, height, normal, frame);

        /// <summary>A horizontal rectangle spanning x0..x1 and z0..z1 at <paramref name="height"/>.</summary>
        public void FlatRect(float x0, float x1, float z0, float z1, float height, Vector3 normal, UvRect frame)
        {
            Quad(
                [new(x0, height, z0), new(x1, height, z0), new(x1, height, z1), new(x0, height, z1)],
                [new(frame.U0, frame.V0), new(frame.U1, frame.V0), new(frame.U1, frame.V1), new(frame.U0, frame.V1)],
                normal);
        }

        /// <summary>A vertical quad at fixed <paramref name="z"/> spanning x0..x1 and y0..y1 facing <paramref name="normal"/>.</summary>
        public void VerticalQuad(float x0, float x1, float y0, float y1, float z, Vector3 normal, float u0, float v0, float u1, float v1)
        {
            Quad(
                [new(x0, y1, z), new(x1, y1, z), new(x1, y0, z), new(x0, y0, z)],
                [new(u0, v0), new(u1, v0), new(u1, v1), new(u0, v1)],
                normal);
        }

        /// <summary>A vertical quad at fixed <paramref name="x"/> spanning z0..z1 and y0..y1 facing <paramref name="normal"/>.</summary>
        public void SideQuad(float x, float z0, float z1, float y0, float y1, Vector3 normal, float u0, float v0, float u1, float v1)
        {
            Quad(
                [new(x, y1, z0), new(x, y1, z1), new(x, y0, z1), new(x, y0, z0)],
                [new(u0, v0), new(u1, v0), new(u1, v1), new(u0, v1)],
                normal);
        }

        /// <summary>Two triangles over four corners in order, wound so the front faces <paramref name="normal"/>.</summary>
        private void Quad(Vector3[] corners, Vector2[] uvs, Vector3 normal)
        {
            uint start = (uint)Positions.Count;
            Positions.AddRange(corners);
            Uvs.AddRange(uvs);
            Normals.AddRange(Enumerable.Repeat(normal, 4));

            // The Engine draws a triangle (a, b, c) from the side cross(b - a, c - a) points to.
            bool forward = Vector3.Dot(Vector3.Cross(corners[1] - corners[0], corners[2] - corners[0]), normal) > 0;
            Indices.AddRange(forward
                ? [start, start + 1, start + 2, start, start + 2, start + 3]
                : [start, start + 2, start + 1, start, start + 3, start + 2]);
        }

        public static AreaGeometry Join(Builder textured, Builder plain, Builder? pit = null, Builder? flats = null)
        {
            List<(uint, uint, uint)> groups = [];
            List<Vector3> positions = [.. textured.Positions];
            List<Vector3> normals = [.. textured.Normals];
            List<Vector2> uvs = [.. textured.Uvs];
            List<uint> indices = [.. textured.Indices];

            if (textured.Indices.Count > 0)
            {
                groups.Add((TexturedSlot, 0, (uint)textured.Indices.Count));
            }

            if (plain.Indices.Count > 0)
            {
                uint offset = (uint)positions.Count;
                uint start = (uint)indices.Count;
                positions.AddRange(plain.Positions);
                normals.AddRange(plain.Normals);
                uvs.AddRange(plain.Uvs);
                indices.AddRange(plain.Indices.Select(index => index + offset));
                groups.Add((PlainSlot, start, (uint)plain.Indices.Count));
            }

            if (pit is not null && pit.Indices.Count > 0)
            {
                uint offset = (uint)positions.Count;
                uint start = (uint)indices.Count;
                positions.AddRange(pit.Positions);
                normals.AddRange(pit.Normals);
                uvs.AddRange(pit.Uvs);
                indices.AddRange(pit.Indices.Select(index => index + offset));
                groups.Add((PitSlot, start, (uint)pit.Indices.Count));
            }

            if (flats is not null && flats.Indices.Count > 0)
            {
                uint offset = (uint)positions.Count;
                uint start = (uint)indices.Count;
                positions.AddRange(flats.Positions);
                normals.AddRange(flats.Normals);
                uvs.AddRange(flats.Uvs);
                indices.AddRange(flats.Indices.Select(index => index + offset));
                groups.Add((FloorCeilingSlot, start, (uint)flats.Indices.Count));
            }

            return new AreaGeometry(
                positions.ToArray(),
                normals.ToArray(),
                uvs.ToArray(),
                indices.ToArray(),
                groups);
        }
    }
}
