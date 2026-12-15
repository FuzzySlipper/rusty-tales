using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Grids;

namespace RustyTales.Core.Campaigns;

/// <summary>Auto-tiling rule declared on a <see cref="TileGlyph"/>.</summary>
public sealed record TileAutotileRule(
    string Mode,
    int? BaseFrame,
    IReadOnlyDictionary<string, int> Frames,
    IReadOnlySet<char> ConnectsTo,
    bool OutOfBoundsSame);

/// <summary>Conditional rendered frame override declared in a tile's <c>tile_when</c> list.</summary>
public sealed record TileFrameOverride(string WhenPath, int Frame);

/// <summary>One semantic tile entry in a compiled <see cref="TilesetDefinition"/>.</summary>
public sealed record TileGlyph(
    char Glyph,
    string Name,
    int? Tile,
    IReadOnlyList<int> Variants,
    TileAutotileRule? Autotile,
    bool Passable,
    bool Door,
    string? Color,
    int MoveCost = 1,
    bool BlocksSight = false,
    string? PassableWhenPath = null,
    string? OnStepPath = null,
    IReadOnlyList<TileFrameOverride>? TileWhen = null);

/// <summary>A validated, compiled tileset definition bound to its sheet asset geometry.</summary>
public sealed class TilesetDefinition
{
    public TilesetDefinition(
        Definition definition,
        Definition sheet,
        int imageWidth,
        int imageHeight,
        int frameWidth,
        int frameHeight,
        int columns,
        int rows,
        int frameCount,
        IReadOnlyDictionary<char, TileGlyph> tiles)
    {
        Definition = definition;
        Sheet = sheet;
        ImageWidth = imageWidth;
        ImageHeight = imageHeight;
        FrameWidth = frameWidth;
        FrameHeight = frameHeight;
        Columns = columns;
        Rows = rows;
        FrameCount = frameCount;
        Tiles = tiles;
        HasConditionalPassability = tiles.Values.Any(tile => tile.PassableWhenPath is not null);
        HasStepEffects = tiles.Values.Any(tile => tile.OnStepPath is not null);
        HasDynamicTiles = tiles.Values.Any(tile => tile.TileWhen is { Count: > 0 });
    }

    public Definition Definition { get; }

    public Definition Sheet { get; }

    public int ImageWidth { get; }

    public int ImageHeight { get; }

    public int FrameWidth { get; }

    public int FrameHeight { get; }

    public int Columns { get; }

    public int Rows { get; }

    public int FrameCount { get; }

    public IReadOnlyDictionary<char, TileGlyph> Tiles { get; }

    /// <summary>Whether any tile in this tileset declares a dynamic <c>passable_when</c> expression.</summary>
    public bool HasConditionalPassability { get; }

    /// <summary>Whether any tile in this tileset declares an <c>on_step</c> effect.</summary>
    public bool HasStepEffects { get; }

    /// <summary>Whether any tile in this tileset declares conditional <c>tile_when</c> frame overrides.</summary>
    public bool HasDynamicTiles { get; }
}

/// <summary>One resolved cell on one tilemap layer.</summary>
public readonly record struct ResolvedTile(
    char Glyph,
    int Frame,
    int Bitmask,
    string? AutotileMode,
    bool Passable,
    bool Door,
    int MoveCost = 1,
    bool BlocksSight = false);

/// <summary>One resolved 2D layer of a compiled <see cref="ResolvedTilemap"/>.</summary>
public sealed class ResolvedTileLayer
{
    private readonly ResolvedTile[,] _cells;

    public ResolvedTileLayer(int width, int height, IReadOnlyList<string> rawRows, ResolvedTile[,] cells)
    {
        Width = width;
        Height = height;
        RawRows = rawRows;
        _cells = cells;
    }

    public int Width { get; }

    public int Height { get; }

    public IReadOnlyList<string> RawRows { get; }

    public ResolvedTile At(int x, int y) => _cells[x, y];
}

/// <summary>One compiled per-building overhead roof footprint in an area.</summary>
public sealed record RoofFootprint(string Id, IReadOnlySet<(int X, int Y)> Cells);

/// <summary>
/// A compiled, auto-tiled multi-layer 2D tilemap shared by Core validation,
/// <see cref="AreaMap"/> synthesis, Studio Workbench rendering, and Game meshes.
/// </summary>
public sealed class ResolvedTilemap : IGridTopology
{
    private static readonly IReadOnlyDictionary<(int X, int Y), string> EmptyCellPassableWhenPaths =
        new Dictionary<(int X, int Y), string>();

    private static readonly IReadOnlyDictionary<(int X, int Y), Facing> EmptyCellOneWay =
        new Dictionary<(int X, int Y), Facing>();

    private static readonly IReadOnlyDictionary<(int X, int Y), IReadOnlySet<Facing>> EmptyCellPassableFrom =
        new Dictionary<(int X, int Y), IReadOnlySet<Facing>>();

    public ResolvedTilemap(
        TilesetDefinition tileset,
        int width,
        int height,
        double? zoom,
        IReadOnlyList<ResolvedTileLayer> layers,
        IReadOnlyDictionary<(int X, int Y), string>? cellPassableWhenPaths = null,
        IReadOnlyDictionary<(int X, int Y), Facing>? cellOneWay = null,
        IReadOnlyDictionary<(int X, int Y), IReadOnlySet<Facing>>? cellPassableFrom = null,
        int? roofLayerIndex = null,
        IReadOnlyList<RoofFootprint>? roofs = null)
    {
        Tileset = tileset;
        Width = width;
        Height = height;
        Zoom = zoom;
        Layers = layers;
        RoofLayerIndex = roofLayerIndex;
        Roofs = roofs ?? [];
        CellPassableWhenPaths = cellPassableWhenPaths is { Count: > 0 }
            ? cellPassableWhenPaths
            : EmptyCellPassableWhenPaths;
        CellOneWay = cellOneWay is { Count: > 0 }
            ? cellOneWay
            : EmptyCellOneWay;
        CellPassableFrom = cellPassableFrom is { Count: > 0 }
            ? cellPassableFrom
            : EmptyCellPassableFrom;
    }

    public TilesetDefinition Tileset { get; }

    public int Width { get; }

    public int Height { get; }

    public bool AllowsDiagonal => false;

    public double? Zoom { get; }

    public IReadOnlyList<ResolvedTileLayer> Layers { get; }

    /// <summary>Optional 0-based index into <see cref="Layers"/> designating the visual-only overhead roof layer.</summary>
    public int? RoofLayerIndex { get; }

    /// <summary>Per-building roof cutaway footprints declared on the owning area.</summary>
    public IReadOnlyList<RoofFootprint> Roofs { get; }

    /// <summary>Per-cell <c>area.cells[].passable_when</c> expression paths keyed by cell coordinate.</summary>
    public IReadOnlyDictionary<(int X, int Y), string> CellPassableWhenPaths { get; }

    /// <summary>Per-cell <c>area.cells[].one_way</c> allowed travel directions keyed by cell coordinate.</summary>
    public IReadOnlyDictionary<(int X, int Y), Facing> CellOneWay { get; }

    /// <summary>Per-cell <c>area.cells[].passable_from</c> allowed approach sides keyed by cell coordinate.</summary>
    public IReadOnlyDictionary<(int X, int Y), IReadOnlySet<Facing>> CellPassableFrom { get; }

    /// <summary>True when any cell declares directional (<c>one_way</c> or <c>passable_from</c>) passability.</summary>
    public bool HasDirectionalPassability => CellOneWay.Count > 0 || CellPassableFrom.Count > 0;

    /// <summary>True when either the tileset has a glyph-level <c>passable_when</c> or this area has per-cell <c>passable_when</c> overrides.</summary>
    public bool HasConditionalPassability => Tileset.HasConditionalPassability || CellPassableWhenPaths.Count > 0;

    /// <summary>Resolves a tileset glyph token (single-character glyph or case-insensitive tile name).</summary>
    public bool TryFindGlyph(string token, out TileGlyph? glyph)
    {
        glyph = null;
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        if (token.Length == 1 && Tileset.Tiles.TryGetValue(token[0], out TileGlyph? exact))
        {
            glyph = exact;
            return true;
        }

        foreach (TileGlyph candidate in Tileset.Tiles.Values)
        {
            if (string.Equals(candidate.Name, token.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                glyph = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>Builds a <see cref="ResolvedTile"/> for a runtime-mutated cell displaying <paramref name="glyphChar"/>.</summary>
    public ResolvedTile ResolveOverrideTile(char glyphChar)
    {
        if (!Tileset.Tiles.TryGetValue(glyphChar, out TileGlyph? glyph))
        {
            return new ResolvedTile(glyphChar, -1, 0, null, Passable: true, Door: false);
        }

        int frame = glyph.Tile
            ?? (glyph.Variants.Count > 0 ? glyph.Variants[0] : (int?)null)
            ?? glyph.Autotile?.BaseFrame
            ?? 0;
        return new ResolvedTile(
            glyph.Glyph,
            frame,
            0,
            glyph.Autotile?.Mode,
            glyph.Passable,
            glyph.Door,
            glyph.MoveCost,
            glyph.BlocksSight);
    }

    /// <summary>Whether moving in <paramref name="moveDirection"/> is allowed to enter cell (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public bool AllowsEntry(int x, int y, Facing moveDirection)
    {
        if (CellOneWay.TryGetValue((x, y), out Facing allowedDirection))
        {
            return moveDirection == allowedDirection;
        }

        if (CellPassableFrom.TryGetValue((x, y), out IReadOnlySet<Facing>? allowedSides))
        {
            return allowedSides.Contains(Facings.Opposite(moveDirection));
        }

        return true;
    }

    /// <summary>Whether moving in <paramref name="moveDirection"/> is allowed to leave cell (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public bool AllowsExit(int x, int y, Facing moveDirection)
    {
        if (CellOneWay.TryGetValue((x, y), out Facing allowedDirection))
        {
            return moveDirection == allowedDirection;
        }

        if (CellPassableFrom.TryGetValue((x, y), out IReadOnlySet<Facing>? allowedSides))
        {
            return !allowedSides.Contains(moveDirection);
        }

        return true;
    }

    /// <summary>
    /// Computes an explicit directional <see cref="Edge"/> between adjacent passable cells
    /// (<paramref name="x"/>, <paramref name="y"/>) and (<paramref name="nx"/>, <paramref name="ny"/>),
    /// or null when both directions are unobstructed (normal Open/Door edge).
    /// </summary>
    public Edge? DirectionalEdge(int x, int y, Facing facing, int nx, int ny)
    {
        if (!HasDirectionalPassability)
        {
            return null;
        }

        bool forwardOk = AllowsExit(x, y, facing) && AllowsEntry(nx, ny, facing);
        Facing reverse = Facings.Opposite(facing);
        bool reverseOk = AllowsExit(nx, ny, reverse) && AllowsEntry(x, y, reverse);
        if (forwardOk && reverseOk)
        {
            return null;
        }

        if (!forwardOk && !reverseOk)
        {
            return Edge.Wall;
        }

        return OneWayEdgeFor(forwardOk ? facing : reverse);
    }

    private static Edge OneWayEdgeFor(Facing allowedDirection) => allowedDirection switch
    {
        Facing.North => Edge.OneWayNorth,
        Facing.South => Edge.OneWaySouth,
        Facing.East => Edge.OneWayEast,
        _ => Edge.OneWayWest,
    };

    public bool Contains(GridCell cell) => cell.X >= 0 && cell.Y >= 0 && cell.X < Width && cell.Y < Height;

    public CellTraits TraitsAt(GridCell cell)
    {
        if (!Contains(cell))
        {
            return new CellTraits(Passable: false, MoveCost: 1, BlocksSight: true, IsDoor: false, Label: null);
        }

        bool passable = true;
        int moveCost = 1;
        bool blocksSight = false;
        bool door = false;
        string? label = null;
        string? specialLabel = null;

        for (int i = 0; i < Layers.Count; i++)
        {
            ResolvedTile tile = Layers[i].At(cell.X, cell.Y);
            if (tile.Frame < 0)
            {
                continue;
            }

            string? glyphName = Tileset.Tiles.TryGetValue(tile.Glyph, out TileGlyph? def) ? def.Name : null;
            if (glyphName is not null)
            {
                label = glyphName;
            }

            if (!tile.Passable)
            {
                passable = false;
                specialLabel = glyphName ?? specialLabel;
            }

            if (tile.MoveCost > moveCost)
            {
                moveCost = tile.MoveCost;
                if (passable)
                {
                    specialLabel = glyphName ?? specialLabel;
                }
            }

            if (tile.BlocksSight)
            {
                blocksSight = true;
                specialLabel ??= glyphName;
            }

            if (tile.Door)
            {
                door = true;
            }
        }

        return new CellTraits(passable, moveCost, blocksSight, passable && door, specialLabel ?? label);
    }

    public bool CanStep(GridCell from, GridCell to)
    {
        if (!Contains(from) || !Contains(to))
        {
            return false;
        }

        int dx = to.X - from.X;
        int dy = to.Y - from.Y;
        if (Math.Abs(dx) + Math.Abs(dy) != 1 || !TraitsAt(to).Passable)
        {
            return false;
        }

        if (!HasDirectionalPassability)
        {
            return true;
        }

        Facing moveDir = dx == 1 ? Facing.East : dx == -1 ? Facing.West : dy == 1 ? Facing.South : Facing.North;
        return AllowsExit(from.X, from.Y, moveDir) && AllowsEntry(to.X, to.Y, moveDir);
    }

    public bool BlocksSightBetween(GridCell from, GridCell to) => false;

    public bool IsPassable(int x, int y)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height)
        {
            return false;
        }

        for (int i = 0; i < Layers.Count; i++)
        {
            ResolvedTile tile = Layers[i].At(x, y);
            if (tile.Frame >= 0 && !tile.Passable)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether cell (x, y) can be entered under at least one state: statically passable tiles
    /// or tiles gated by a dynamic <c>passable_when</c> expression. Used for static entry/door
    /// validation and reachability analysis.
    /// </summary>
    public bool IsPotentiallyPassable(int x, int y)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height)
        {
            return false;
        }

        if (CellPassableWhenPaths.ContainsKey((x, y)))
        {
            return true;
        }

        for (int i = 0; i < Layers.Count; i++)
        {
            ResolvedTile tile = Layers[i].At(x, y);
            if (tile.Frame >= 0 && !tile.Passable)
            {
                if (!Tileset.Tiles.TryGetValue(tile.Glyph, out TileGlyph? glyph) || glyph.PassableWhenPath is null)
                {
                    return false;
                }
            }
        }

        return true;
    }

    public bool HasDoorTile(int x, int y)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height)
        {
            return false;
        }

        for (int i = 0; i < Layers.Count; i++)
        {
            ResolvedTile tile = Layers[i].At(x, y);
            if (tile.Frame >= 0 && tile.Door)
            {
                return true;
            }
        }

        return false;
    }

    public bool IsDoor(int x, int y) => IsPassable(x, y) && HasDoorTile(x, y);

    /// <summary>
    /// Synthesizes an <see cref="AreaMap"/> from tile passability and door flags so
    /// tile-first overhead areas reuse Core movement, doors, minimap, saves, and BFS
    /// reachability without a parallel map topology system.
    /// </summary>
    public AreaMap SynthesizeAreaMap(
        bool wrap = false,
        bool allowConditional = false,
        bool openNorth = false,
        bool openEast = false,
        bool openSouth = false,
        bool openWest = false)
    {
        return AreaMap.FromPassabilityLive(
            Width,
            Height,
            allowConditional ? IsPotentiallyPassable : IsPassable,
            HasDoorTile,
            wrap,
            openNorth,
            openEast,
            openSouth,
            openWest,
            HasDirectionalPassability ? DirectionalEdge : null);
    }
}

/// <summary>
/// Pure-.NET deterministic auto-tiler supporting:
/// <list type="bullet">
/// <item><description><c>4bit</c>: 16 cardinal masks (N=1, E=2, S=4, W=8).</description></item>
/// <item><description><c>wall_top</c>: 3/4 Ultima/SKALD front wall vs roof/top cap.</description></item>
/// <item><description><c>blob47</c>: 47-tile corner-aware Wang blob bitmasking.</description></item>
/// <item><description>Coordinate-seeded deterministic <c>variants</c>.</description></item>
/// </list>
/// </summary>
public static class AutoTiler
{
    /// <summary>
    /// Maps each of the 47 valid 8-bit Wang blob masks (N=1, NE=2, E=4, SE=8, S=16, SW=32, W=64, NW=128,
    /// where diagonals are set only when both adjacent cardinals are set) to a canonical sequential index 0..46.
    /// </summary>
    public static IReadOnlyDictionary<int, int> Blob47Index { get; } = BuildBlob47Table();

    private static Dictionary<int, int> BuildBlob47Table()
    {
        int[] masks =
        [
            0, 1, 4, 5, 7, 16, 17, 20, 21, 23, 28, 29, 31, 64, 65, 68,
            69, 71, 80, 81, 84, 85, 87, 92, 93, 95, 112, 113, 116, 117, 119, 124,
            125, 127, 193, 197, 199, 209, 213, 215, 221, 223, 241, 245, 247, 253, 255,
        ];
        Dictionary<int, int> map = new(masks.Length);
        for (int i = 0; i < masks.Length; i++)
        {
            map[masks[i]] = i;
        }

        return map;
    }

    public static ResolvedTilemap Resolve(
        TilesetDefinition tileset,
        IReadOnlyList<IReadOnlyList<string>> layers,
        double? zoom,
        IReadOnlyDictionary<(int X, int Y), string>? cellPassableWhenPaths = null,
        IReadOnlyDictionary<(int X, int Y), Facing>? cellOneWay = null,
        IReadOnlyDictionary<(int X, int Y), IReadOnlySet<Facing>>? cellPassableFrom = null,
        int? roofLayerIndex = null,
        IReadOnlyList<RoofFootprint>? roofs = null)
    {
        int height = layers.Count > 0 ? layers[0].Count : 0;
        int width = height > 0 ? layers[0][0].Length : 0;
        List<ResolvedTileLayer> resolvedLayers = new(layers.Count);

        for (int layerIndex = 0; layerIndex < layers.Count; layerIndex++)
        {
            bool isRoofLayer = roofLayerIndex == layerIndex;
            IReadOnlyList<string> rows = layers[layerIndex];
            ResolvedTile[,] cells = new ResolvedTile[width, height];
            for (int y = 0; y < height; y++)
            {
                string row = rows[y];
                for (int x = 0; x < width; x++)
                {
                    char glyph = row[x];
                    if (glyph == ' ' || !tileset.Tiles.TryGetValue(glyph, out TileGlyph? def))
                    {
                        cells[x, y] = new ResolvedTile(glyph, -1, 0, null, true, false);
                        continue;
                    }

                    (int frame, int bitmask) = ResolveCell(def, rows, width, height, x, y, layerIndex, tileset.FrameCount);
                    cells[x, y] = isRoofLayer
                        ? new ResolvedTile(glyph, frame, bitmask, def.Autotile?.Mode, Passable: true, Door: false, MoveCost: 1, BlocksSight: false)
                        : new ResolvedTile(glyph, frame, bitmask, def.Autotile?.Mode, def.Passable, def.Door, def.MoveCost, def.BlocksSight);
                }
            }

            resolvedLayers.Add(new ResolvedTileLayer(width, height, rows.ToList(), cells));
        }

        return new ResolvedTilemap(tileset, width, height, zoom, resolvedLayers, cellPassableWhenPaths, cellOneWay, cellPassableFrom, roofLayerIndex, roofs);
    }

    /// <summary>Computes the frame index and bitmask for a single cell given a 3×3 neighborhood predicate.</summary>
    public static (int Frame, int Bitmask) ResolveNeighborhood(
        TileGlyph def,
        bool n,
        bool ne,
        bool e,
        bool se,
        bool s,
        bool sw,
        bool w,
        bool nw,
        int x,
        int y,
        int layerIndex,
        int frameCount)
    {
        if (def.Autotile is TileAutotileRule rule)
        {
            if (rule.Mode == "4bit")
            {
                int mask = (n ? 1 : 0) | (e ? 2 : 0) | (s ? 4 : 0) | (w ? 8 : 0);
                int frame = rule.Frames.TryGetValue(mask.ToString(System.Globalization.CultureInfo.InvariantCulture), out int explicitFrame)
                    ? explicitFrame
                    : rule.BaseFrame is int baseIdx
                        ? baseIdx + mask
                        : def.Tile ?? 0;
                return (ClampFrame(frame, frameCount), mask);
            }

            if (rule.Mode == "wall_top")
            {
                // Bitmask encodes: bit 0 = N connected, bit 1 = S connected.
                int mask = (n ? 1 : 0) | (s ? 2 : 0);
                int frame;
                if (!s)
                {
                    frame = rule.Frames.TryGetValue("front", out int explicitFront)
                        ? explicitFront
                        : rule.BaseFrame ?? def.Tile ?? 0;
                }
                else if (!n && rule.Frames.TryGetValue("cap", out int explicitCap))
                {
                    frame = explicitCap;
                }
                else
                {
                    frame = rule.Frames.TryGetValue("top", out int explicitTop)
                        ? explicitTop
                        : rule.BaseFrame is int baseIdx
                            ? baseIdx + 1
                            : def.Tile ?? 0;
                }

                return (ClampFrame(frame, frameCount), mask);
            }

            if (rule.Mode == "blob47")
            {
                int mask = (n ? 1 : 0)
                    | (n && e && ne ? 2 : 0)
                    | (e ? 4 : 0)
                    | (s && e && se ? 8 : 0)
                    | (s ? 16 : 0)
                    | (s && w && sw ? 32 : 0)
                    | (w ? 64 : 0)
                    | (n && w && nw ? 128 : 0);
                int blobIdx = Blob47Index.TryGetValue(mask, out int idx) ? idx : 0;
                int frame;
                if (rule.Frames.TryGetValue(mask.ToString(System.Globalization.CultureInfo.InvariantCulture), out int byMask))
                {
                    frame = byMask;
                }
                else if (rule.Frames.TryGetValue($"b{blobIdx}", out int byBlobKey))
                {
                    frame = byBlobKey;
                }
                else if (rule.BaseFrame is int baseIdx)
                {
                    frame = baseIdx + blobIdx;
                }
                else
                {
                    frame = def.Tile ?? 0;
                }

                return (ClampFrame(frame, frameCount), mask);
            }
        }

        if (def.Variants.Count > 0)
        {
            uint hash = HashCell(x, y, layerIndex);
            int picked = def.Variants[(int)(hash % (uint)def.Variants.Count)];
            return (ClampFrame(picked, frameCount), 0);
        }

        return (ClampFrame(def.Tile ?? 0, frameCount), 0);
    }

    private static (int Frame, int Bitmask) ResolveCell(
        TileGlyph def,
        IReadOnlyList<string> rows,
        int width,
        int height,
        int x,
        int y,
        int layerIndex,
        int frameCount)
    {
        if (def.Autotile is not TileAutotileRule rule)
        {
            return ResolveNeighborhood(def, false, false, false, false, false, false, false, false, x, y, layerIndex, frameCount);
        }

        bool Matches(int nx, int ny)
        {
            if (nx < 0 || ny < 0 || nx >= width || ny >= height)
            {
                return rule.OutOfBoundsSame;
            }

            char other = rows[ny][nx];
            return other == def.Glyph || rule.ConnectsTo.Contains(other);
        }

        return ResolveNeighborhood(
            def,
            n: Matches(x, y - 1),
            ne: Matches(x + 1, y - 1),
            e: Matches(x + 1, y),
            se: Matches(x + 1, y + 1),
            s: Matches(x, y + 1),
            sw: Matches(x - 1, y + 1),
            w: Matches(x - 1, y),
            nw: Matches(x - 1, y - 1),
            x,
            y,
            layerIndex,
            frameCount);
    }

    private static uint HashCell(int x, int y, int layer)
    {
        unchecked
        {
            uint h = ((uint)x * 374761393u) ^ ((uint)y * 668265263u) ^ ((uint)(layer + 1) * 1442695041u);
            h = (h ^ (h >> 13)) * 1274126177u;
            return h ^ (h >> 16);
        }
    }

    private static int ClampFrame(int frame, int frameCount) =>
        frameCount <= 0 ? 0 : Math.Clamp(frame, 0, frameCount - 1);

    /// <summary>Reads an area's authored view mode (<c>"overhead"</c>, <c>"isometric"</c>, or default <c>"first_person"</c>).</summary>
    public static string ViewOf(Definition area) =>
        area.Json.TryGetProperty("view", out JsonElement view) && view.ValueKind == JsonValueKind.String
            ? view.GetString()!
            : "first_person";

    /// <summary>True when <paramref name="area"/> uses a top-down or isometric view (<c>"overhead"</c> or <c>"isometric"</c>).</summary>
    public static bool IsTopDownView(Definition area) => ViewOf(area) is "overhead" or "isometric";

    /// <summary>Returns the declared seamless border exit sides on <paramref name="area"/>.</summary>
    public static (bool North, bool East, bool South, bool West) ExitBordersOf(Definition area)
    {
        if (!area.Json.TryGetProperty("exits", out JsonElement exits) || exits.ValueKind != JsonValueKind.Object)
        {
            return (false, false, false, false);
        }

        return (
            exits.TryGetProperty("north", out _),
            exits.TryGetProperty("east", out _),
            exits.TryGetProperty("south", out _),
            exits.TryGetProperty("west", out _));
    }

    /// <summary>Returns the canonical <see cref="AreaMap"/> for <paramref name="area"/>, parsing <c>map</c> or synthesizing from its tilemap.</summary>
    public static AreaMap MapOf(RuleSet rules, Definition area)
    {
        bool wrap = area.Json.TryGetProperty("wrap", out JsonElement wrapEl) && wrapEl.ValueKind == JsonValueKind.True;
        if (area.Json.TryGetProperty("map", out JsonElement mapEl))
        {
            List<string> rows = mapEl.EnumerateArray().Select(row => row.GetString()!).ToList();
            AreaMap parsed = AreaMap.Parse(rows, [])!;
            parsed.Wrap = wrap;
            return parsed;
        }

        if (rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap))
        {
            (bool openN, bool openE, bool openS, bool openW) = ExitBordersOf(area);
            return tilemap.SynthesizeAreaMap(wrap, allowConditional: true, openN, openE, openS, openW);
        }

        if (area.Json.TryGetProperty("continuous", out JsonElement continuous))
        {
            (int cw, int ch) = Domains.ContinuousAreaConfig.GridExtentOf(continuous);
            return AreaMap.FromPassabilityLive(cw, ch, (_, _) => true, (_, _) => false, wrap);
        }

        throw new InvalidOperationException($"Area '{area.QualifiedId}' has neither a map, a compiled tilemap, nor a continuous block.");
    }
}
