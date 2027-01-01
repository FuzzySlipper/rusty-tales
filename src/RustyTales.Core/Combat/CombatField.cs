using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Grids;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Combat;

/// <summary>A cell on a combat field: X across from the first side's edge, Y down, and optional 0-based story <see cref="Floor"/> for multi-story buildings (#13375).</summary>
public readonly record struct Cell(int X, int Y, int Floor = 0)
{
    public static implicit operator GridCell(Cell cell) => new(cell.X, cell.Y);

    public static implicit operator Cell(GridCell cell) => new(cell.X, cell.Y, 0);
}

/// <summary>A kind of ground the combat field declares: whether creatures can enter it, what entering costs and whether it blocks sight.</summary>
public sealed record Terrain(char Key, string Name, bool Passable, int Cost, bool BlocksSight, bool FromTilemap = false);

/// <summary>
/// A combat definition's field: a grid of cells or shared zone cells, and how
/// distance is counted on it ("chebyshev": a diagonal step is 1;
/// "manhattan": only straight steps).
/// The first side starts on the left edge and the second on the right, rank
/// after rank inward; further sides fill in after them. An encounter may lay
/// the field's terrain over it; every other cell is open ground.
/// </summary>
public sealed class CombatField : IGridTopology
{
    /// <summary>The character an encounter's terrain rows use for open ground.</summary>
    public const char Open = '.';

    private readonly Dictionary<Cell, Terrain> _terrain;
    private readonly Dictionary<(Cell From, Cell To), BlockedEdge> _blockedEdges;
    private readonly Dictionary<Cell, float> _floorHeights;
    private readonly Dictionary<Cell, IReadOnlyList<Cell>> _verticalLinks;
    private readonly Func<Cell, Cell, bool>? _canSee3D;
    private readonly HashSet<Cell> _fieldBlockedCells = [];
    private readonly HashSet<Cell> _fieldOpaqueCells = [];

    private CombatField(
        Definition combat,
        Definition? encounter,
        int width,
        int height,
        bool zones,
        bool diagonal,
        Dictionary<Cell, Terrain> terrain,
        float figureScale,
        string movementUnit,
        float? strideMetres,
        int? strideCells,
        Dictionary<(Cell From, Cell To), BlockedEdge>? blockedEdges = null,
        IReadOnlyDictionary<Cell, float>? floorHeights = null,
        IReadOnlyDictionary<Cell, IReadOnlyList<Cell>>? verticalLinks = null,
        Func<Cell, Cell, bool>? canSee3D = null)
    {
        Combat = combat;
        Encounter = encounter;
        Width = width;
        Height = height;
        Zones = zones;
        Diagonal = diagonal;
        _terrain = terrain;
        FigureScale = figureScale;
        MovementUnit = movementUnit;
        StrideMetres = strideMetres;
        StrideCells = strideCells;
        _blockedEdges = blockedEdges ?? [];
        _floorHeights = floorHeights is not null ? new Dictionary<Cell, float>(floorHeights) : [];
        _verticalLinks = verticalLinks is not null ? new Dictionary<Cell, IReadOnlyList<Cell>>(verticalLinks) : [];
        _canSee3D = canSee3D;
        HasMultiStory = _floorHeights.Keys.Any(c => c.Floor > 0);
    }

    /// <summary>The combat definition the field belongs to.</summary>
    public Definition Combat { get; }

    /// <summary>The encounter whose terrain was applied, when one supplied it.</summary>
    public Definition? Encounter { get; }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Uniform scale multiplier applied to combatant figures on this combat field (default 1.0).</summary>
    public float FigureScale { get; }

    /// <summary>Unit used by combat move action distances: <c>"cells"</c> (default) or <c>"metres"</c> (#13375 R13375-8).</summary>
    public string MovementUnit { get; }

    /// <summary>Optional stride length in metres per unit of combat movement budget (#13375 R13375-8).</summary>
    public float? StrideMetres { get; }

    /// <summary>Optional explicit cells per unit of combat movement budget (#13375 R13375-8).</summary>
    public int? StrideCells { get; }

    /// <summary>Whether cells are shared zones rather than single-occupant grid squares.</summary>
    public bool Zones { get; }

    /// <summary>Whether a diagonal step counts as one (chebyshev) rather than not existing (manhattan).</summary>
    public bool Diagonal { get; }

    /// <summary>Whether this field has multi-story walkable levels (<see cref="Cell.Floor"/> &gt; 0) (#13375 R13375-9).</summary>
    public bool HasMultiStory { get; }

    /// <summary>The cells that aren't open ground, and what is on them.</summary>
    public IReadOnlyDictionary<Cell, Terrain> Terrain => _terrain;

    /// <summary>Directed edge barriers between adjacent cells (thin walls, closed doors, steep cliffs).</summary>
    public IReadOnlyDictionary<(Cell From, Cell To), BlockedEdge> BlockedEdges => _blockedEdges;

    /// <summary>Walkable elevation in Tales cells for each multi-story <see cref="Cell"/> when projected from 3D structures.</summary>
    public IReadOnlyDictionary<Cell, float> FloorHeights => _floorHeights;

    /// <summary>Walkable cross-story links (stairs, ramps, ladders) keyed by source cell.</summary>
    public IReadOnlyDictionary<Cell, IReadOnlyList<Cell>> VerticalLinks => _verticalLinks;

    /// <summary>
    /// Converts an authored combat move distance into cell-cost budget using <see cref="MovementUnit"/>,
    /// <see cref="StrideMetres"/>, <see cref="StrideCells"/>, and the live grid's <paramref name="cellSize"/> (#13375 R13375-8).
    /// </summary>
    public int MovementBudgetCells(decimal authoredDistance, float cellSize)
    {
        if (authoredDistance <= 0m)
        {
            return 0;
        }

        decimal effectiveCellSize = cellSize > 0.01f ? (decimal)cellSize : 1m;
        decimal scale = 1m;
        if (string.Equals(MovementUnit, "metres", StringComparison.OrdinalIgnoreCase))
        {
            scale = 1m / effectiveCellSize;
        }
        else if (StrideMetres is float strideM && strideM > 0f)
        {
            scale = (decimal)strideM / effectiveCellSize;
        }
        else if (StrideCells is int strideC && strideC > 0)
        {
            scale = strideC;
        }

        return Math.Max(0, (int)Math.Floor((authoredDistance * scale) + 1e-6m));
    }

    /// <summary>Clears any terrain obstacle on <paramref name="cell"/>, turning it into open ground.</summary>
    public bool OpenCell(Cell cell) => _terrain.Remove(cell);

    /// <summary>
    /// The combat definition's field for a live pending combat, applying any
    /// terrain cells already cleared by encounter floor triggers.
    /// </summary>
    public static CombatField? ForPending(
        RuleSet rules,
        PendingCombatState pending,
        ProjectedBattlefield? projected = null)
    {
        CombatField? field = Of(
            rules,
            pending.Combat,
            pending.Encounter,
            projected?.Terrain,
            projected?.Tilemap,
            projected?.BlockedEdges,
            projected?.FloorHeights,
            projected?.VerticalLinks,
            projected?.CanSee3D);
        if (field is not null && pending.Continuation?.OpenedCells is { Count: > 0 } openedCells)
        {
            foreach (Cell cell in openedCells)
            {
                field.OpenCell(cell);
            }
        }

        if (field is not null && pending.Continuation?.ActiveFields is { Count: > 0 } activeFields)
        {
            field.SetFieldBlockers(
                activeFields.Where(effect => effect.BlocksMovement).SelectMany(effect => effect.Cells),
                activeFields.Where(effect => effect.BlocksSight).SelectMany(effect => effect.Cells));
        }

        return field;
    }

    /// <summary>
    /// The combat definition's field with the encounter's compiled tilemap (if any) and explicit
    /// terrain laid over it, or null when the combat has no positional field.
    /// </summary>
    public static CombatField? Of(
        RuleSet rules,
        Definition combat,
        Definition? encounter = null,
        IReadOnlyDictionary<Cell, Terrain>? baseTerrain = null,
        ResolvedTilemap? tilemapOverride = null,
        IReadOnlyDictionary<(Cell From, Cell To), BlockedEdge>? blockedEdges = null,
        IReadOnlyDictionary<Cell, float>? floorHeights = null,
        IReadOnlyDictionary<Cell, IReadOnlyList<Cell>>? verticalLinks = null,
        Func<Cell, Cell, bool>? canSee3D = null)
    {
        ResolvedTilemap? tilemap = tilemapOverride;
        if (tilemap is null && encounter is not null && rules.EncounterTilemaps.TryGetValue(encounter, out ResolvedTilemap? encTm))
        {
            tilemap = encTm;
        }

        return Of(combat, encounter, tilemap, baseTerrain, blockedEdges, floorHeights, verticalLinks, canSee3D);
    }

    /// <summary>
    /// The combat definition's field, or null when its fights have no
    /// positions, with any projected base terrain, tilemap terrain, and encounter
    /// terrain laid over it (later layers override earlier ones per cell).
    /// </summary>
    public static CombatField? Of(
        Definition combat,
        Definition? encounter = null,
        ResolvedTilemap? tilemap = null,
        IReadOnlyDictionary<Cell, Terrain>? baseTerrain = null,
        IReadOnlyDictionary<(Cell From, Cell To), BlockedEdge>? blockedEdges = null,
        IReadOnlyDictionary<Cell, float>? floorHeights = null,
        IReadOnlyDictionary<Cell, IReadOnlyList<Cell>>? verticalLinks = null,
        Func<Cell, Cell, bool>? canSee3D = null)
    {
        if (!combat.Json.TryGetProperty("field", out JsonElement field))
        {
            return null;
        }

        int width = field.GetProperty("width").GetInt32();
        int height = field.GetProperty("height").GetInt32();
        float figureScale = field.TryGetProperty("figure_scale", out JsonElement figureScaleEl) && figureScaleEl.ValueKind == JsonValueKind.Number
            ? (float)figureScaleEl.GetDouble()
            : 1f;
        if (!float.IsFinite(figureScale) || figureScale <= 0f)
        {
            figureScale = 1f;
        }

        string movementUnit = field.TryGetProperty("movement_unit", out JsonElement unitEl) && unitEl.ValueKind == JsonValueKind.String
            ? unitEl.GetString()!
            : "cells";
        float? strideMetres = field.TryGetProperty("stride", out JsonElement strideEl) && strideEl.ValueKind == JsonValueKind.Number && strideEl.GetDouble() > 0
            ? (float)strideEl.GetDouble()
            : null;
        int? strideCells = field.TryGetProperty("stride_cells", out JsonElement strideCellsEl) && strideCellsEl.ValueKind == JsonValueKind.Number && strideCellsEl.GetInt32() > 0
            ? strideCellsEl.GetInt32()
            : null;

        bool zones = field.TryGetProperty("mode", out JsonElement mode) && mode.GetString() == "zones";
        bool diagonal = !field.TryGetProperty("metric", out JsonElement metric) || metric.GetString() == "chebyshev";
        Dictionary<char, Terrain> kinds = Kinds(field);
        Dictionary<Cell, Terrain> terrain = [];

        if (baseTerrain is not null)
        {
            foreach ((Cell cell, Terrain value) in baseTerrain)
            {
                if (cell.X >= 0 && cell.Y >= 0 && cell.X < width && cell.Y < height)
                {
                    terrain[cell] = value;
                }
            }
        }

        if (tilemap is not null && tilemap.Width == width && tilemap.Height == height)
        {
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    CellTraits traits = tilemap.TraitsAt(new GridCell(x, y));
                    if (!traits.Passable || traits.MoveCost > 1 || traits.BlocksSight)
                    {
                        char key = TopGlyphAt(tilemap, x, y);
                        terrain[new Cell(x, y)] = new Terrain(
                            key,
                            traits.Label ?? "Obstacle",
                            traits.Passable,
                            traits.MoveCost,
                            traits.BlocksSight,
                            FromTilemap: true);
                    }
                    else
                    {
                        terrain.Remove(new Cell(x, y));
                    }
                }
            }
        }

        if (encounter is not null && encounter.Json.TryGetProperty("terrain", out JsonElement rows))
        {
            int y = 0;
            foreach (JsonElement row in rows.EnumerateArray())
            {
                string text = row.GetString()!;
                for (int x = 0; x < text.Length; x++)
                {
                    if (kinds.TryGetValue(text[x], out Terrain? kind))
                    {
                        terrain[new Cell(x, y)] = kind;
                    }
                }

                y++;
            }
        }

        Dictionary<(Cell From, Cell To), BlockedEdge>? edges = null;
        if (blockedEdges is { Count: > 0 })
        {
            edges = new Dictionary<(Cell From, Cell To), BlockedEdge>(blockedEdges.Count);
            foreach (((Cell from, Cell to), BlockedEdge edge) in blockedEdges)
            {
                if (from.X >= 0 && from.Y >= 0 && from.X < width && from.Y < height
                    && to.X >= 0 && to.Y >= 0 && to.X < width && to.Y < height)
                {
                    edges[(from, to)] = edge;
                }
            }
        }

        return new CombatField(
            combat,
            encounter,
            width,
            height,
            zones,
            diagonal,
            terrain,
            figureScale,
            movementUnit,
            strideMetres,
            strideCells,
            edges,
            floorHeights,
            verticalLinks,
            canSee3D);
    }

    private static char TopGlyphAt(ResolvedTilemap tilemap, int x, int y)
    {
        char best = '#';
        for (int i = tilemap.Layers.Count - 1; i >= 0; i--)
        {
            ResolvedTile tile = tilemap.Layers[i].At(x, y);
            if (tile.Frame >= 0)
            {
                if (!tile.Passable || tile.BlocksSight || tile.MoveCost > 1)
                {
                    return tile.Glyph;
                }

                best = tile.Glyph;
            }
        }

        return best;
    }

    /// <summary>The terrain kinds a combat definition's field declares, by key.</summary>
    public static Dictionary<char, Terrain> Kinds(JsonElement field)
    {
        Dictionary<char, Terrain> kinds = [];
        if (!field.TryGetProperty("terrain", out JsonElement terrain))
        {
            return kinds;
        }

        foreach (JsonProperty entry in terrain.EnumerateObject())
        {
            JsonElement kind = entry.Value;
            kinds[entry.Name[0]] = new Terrain(
                entry.Name[0],
                kind.GetProperty("name").GetString()!,
                !kind.TryGetProperty("passable", out JsonElement passable) || passable.GetBoolean(),
                kind.TryGetProperty("cost", out JsonElement cost) ? cost.GetInt32() : 1,
                kind.TryGetProperty("blocks_sight", out JsonElement sight) && sight.GetBoolean());
        }

        return kinds;
    }

    public bool AllowsDiagonal => Diagonal;

    public int Distance(Cell a, Cell b)
    {
        int horiz = GridSearch.Distance((GridCell)a, (GridCell)b, Diagonal);
        int dz = Math.Abs(a.Floor - b.Floor);
        return Diagonal ? Math.Max(horiz, dz) : horiz + dz;
    }

    public bool Contains(Cell cell)
    {
        if (cell.X < 0 || cell.Y < 0 || cell.X >= Width || cell.Y >= Height || cell.Floor < 0)
        {
            return false;
        }

        if (_floorHeights.Count > 0)
        {
            return _floorHeights.ContainsKey(cell) || (cell.Floor == 0 && _terrain.ContainsKey(cell));
        }

        return cell.Floor == 0;
    }

    public bool Contains(GridCell cell) => Contains((Cell)cell);

    /// <summary>Updates dynamic cell blockers contributed by active persistent combat fields.</summary>
    public void SetFieldBlockers(IEnumerable<Cell> impassable, IEnumerable<Cell> opaque)
    {
        _fieldBlockedCells.Clear();
        foreach (Cell cell in impassable)
        {
            _fieldBlockedCells.Add(cell);
        }

        _fieldOpaqueCells.Clear();
        foreach (Cell cell in opaque)
        {
            _fieldOpaqueCells.Add(cell);
        }
    }

    /// <summary>Whether a creature can stand in the cell.</summary>
    public bool Passable(Cell cell) => Contains(cell)
        && (!_terrain.TryGetValue(cell, out Terrain? terrain) || terrain.Passable)
        && !_fieldBlockedCells.Contains(cell);

    /// <summary>The movement it takes to enter the cell: 1 on open ground.</summary>
    public int Cost(Cell cell) => _terrain.TryGetValue(cell, out Terrain? terrain) ? terrain.Cost : 1;

    /// <summary>Enumerates all cells across all walkable stories in this field.</summary>
    public IEnumerable<Cell> AllCells()
    {
        if (_floorHeights.Count > 0)
        {
            foreach (Cell cell in _floorHeights.Keys)
            {
                yield return cell;
            }

            yield break;
        }

        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                yield return new Cell(x, y, 0);
            }
        }
    }

    public CellTraits TraitsAt(GridCell cell)
    {
        if (!Contains(cell))
        {
            return new CellTraits(Passable: false, MoveCost: 1, BlocksSight: true, IsDoor: false, Label: null);
        }

        Cell gridCell = (Cell)cell;
        bool fieldBlocked = _fieldBlockedCells.Contains(gridCell);
        bool fieldOpaque = _fieldOpaqueCells.Contains(gridCell);
        return _terrain.TryGetValue(gridCell, out Terrain? terrain)
            ? new CellTraits(terrain.Passable && !fieldBlocked, terrain.Cost, terrain.BlocksSight || fieldOpaque, IsDoor: false, Label: terrain.Name)
            : new CellTraits(Passable: !fieldBlocked, MoveCost: 1, BlocksSight: fieldOpaque, IsDoor: false, Label: null);
    }

    public bool CanStep(GridCell from, GridCell to) => CanStep((Cell)from, (Cell)to);

    /// <summary>
    /// Whether a single-cell creature can step directly from <paramref name="from"/> to <paramref name="to"/>,
    /// honoring same-floor edge barriers, diagonal corner rules, and cross-story stair/ladder links (#13375).
    /// </summary>
    public bool CanStep(Cell from, Cell to)
    {
        if (!Contains(from) || !Contains(to) || !Passable(to) || from == to)
        {
            return false;
        }

        if (_verticalLinks.TryGetValue(from, out IReadOnlyList<Cell>? links))
        {
            for (int i = 0; i < links.Count; i++)
            {
                if (links[i] == to)
                {
                    return !IsMovementBlockedBetween(from, to);
                }
            }
        }

        if (from.Floor != to.Floor)
        {
            return false;
        }

        int dx = Math.Abs(to.X - from.X);
        int dy = Math.Abs(to.Y - from.Y);
        if (dx == 0 && dy == 0)
        {
            return false;
        }

        if (dx + dy == 1)
        {
            return !IsMovementBlockedBetween(from, to);
        }

        if (!Diagonal || dx > 1 || dy > 1)
        {
            return false;
        }

        // Prevent cutting diagonally across an edge-blocked wall corner.
        if (_blockedEdges.Count > 0 || HasMultiStory)
        {
            Cell cornerA = new(to.X, from.Y, from.Floor);
            Cell cornerB = new(from.X, to.Y, from.Floor);
            bool viaA = Contains(cornerA) && Passable(cornerA)
                && !IsMovementBlockedBetween(from, cornerA)
                && !IsMovementBlockedBetween(cornerA, to);
            bool viaB = Contains(cornerB) && Passable(cornerB)
                && !IsMovementBlockedBetween(from, cornerB)
                && !IsMovementBlockedBetween(cornerB, to);
            if (!viaA && !viaB)
            {
                return false;
            }
        }

        return true;
    }

    private bool IsMovementBlockedBetween(Cell from, Cell to) =>
        _blockedEdges.TryGetValue((from, to), out BlockedEdge edge) && edge.BlocksMovement;

    public bool BlocksSightBetween(GridCell from, GridCell to) =>
        _blockedEdges.TryGetValue(((Cell)from, (Cell)to), out BlockedEdge edge) && edge.BlocksSight;

    /// <summary>Whether an actor of footprint <paramref name="width"/> x <paramref name="height"/> can stand anchored at <paramref name="anchor"/> without overlapping impassable terrain, internal wall edges, or <paramref name="blocked"/> cells (#13375 R13375-7).</summary>
    public bool CanOccupy(Cell anchor, int width, int height, IReadOnlySet<Cell>? blocked = null)
    {
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        if (w == 1 && h == 1)
        {
            return Passable(anchor) && (Zones || blocked is null || !blocked.Contains(anchor));
        }

        for (int dy = 0; dy < h; dy++)
        {
            for (int dx = 0; dx < w; dx++)
            {
                Cell c = new(anchor.X + dx, anchor.Y + dy, anchor.Floor);
                if (!Passable(c) || (!Zones && blocked is not null && blocked.Contains(c)))
                {
                    return false;
                }

                if (dx + 1 < w)
                {
                    Cell east = new(c.X + 1, c.Y, c.Floor);
                    if (!CanStep(c, east))
                    {
                        return false;
                    }
                }

                if (dy + 1 < h)
                {
                    Cell south = new(c.X, c.Y + 1, c.Floor);
                    if (!CanStep(c, south))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    /// <summary>Whether an actor of footprint <paramref name="width"/> x <paramref name="height"/> can step from <paramref name="from"/> to <paramref name="to"/> without clipping walls, narrow doorways, or blocked cells (#13375 R13375-7).</summary>
    public bool CanStepFootprint(Cell from, Cell to, int width, int height, IReadOnlySet<Cell>? blocked = null)
    {
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        if (w == 1 && h == 1)
        {
            return CanStep(from, to) && (Zones || blocked is null || !blocked.Contains(to));
        }

        if (!CanOccupy(to, w, h, blocked))
        {
            return false;
        }

        for (int dy = 0; dy < h; dy++)
        {
            for (int dx = 0; dx < w; dx++)
            {
                Cell src = new(from.X + dx, from.Y + dy, from.Floor);
                Cell dst = new(to.X + dx, to.Y + dy, to.Floor);
                if (!CanStep(src, dst))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Movement cost for an actor of footprint <paramref name="width"/> x <paramref name="height"/> entering <paramref name="to"/>.</summary>
    public int FootprintCost(Cell to, int width, int height)
    {
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        if (w == 1 && h == 1)
        {
            return Cost(to);
        }

        int maxCost = 1;
        for (int dy = 0; dy < h; dy++)
        {
            for (int dx = 0; dx < w; dx++)
            {
                int c = Cost(new Cell(to.X + dx, to.Y + dy, to.Floor));
                if (c > maxCost)
                {
                    maxCost = c;
                }
            }
        }

        return maxCost;
    }

    /// <summary>Shortest cell distance between any occupied cell of A and any occupied cell of B (#13375 R13375-7).</summary>
    public int FootprintDistance(Cell a, int aw, int ah, Cell b, int bw, int bh)
    {
        int wA = Math.Max(1, aw);
        int hA = Math.Max(1, ah);
        int wB = Math.Max(1, bw);
        int hB = Math.Max(1, bh);
        if (wA == 1 && hA == 1 && wB == 1 && hB == 1)
        {
            return Distance(a, b);
        }

        int best = int.MaxValue;
        for (int dya = 0; dya < hA; dya++)
        {
            for (int dxa = 0; dxa < wA; dxa++)
            {
                Cell ca = new(a.X + dxa, a.Y + dya, a.Floor);
                for (int dyb = 0; dyb < hB; dyb++)
                {
                    for (int dxb = 0; dxb < wB; dxb++)
                    {
                        Cell cb = new(b.X + dxb, b.Y + dyb, b.Floor);
                        int d = Distance(ca, cb);
                        if (d < best)
                        {
                            best = d;
                        }
                    }
                }
            }
        }

        return best;
    }

    /// <summary>Whether any cell of A's footprint has clear line of sight to any cell of B's footprint (#13375 R13375-7).</summary>
    public bool CanSeeFootprint(Cell a, int aw, int ah, Cell b, int bw, int bh)
    {
        int wA = Math.Max(1, aw);
        int hA = Math.Max(1, ah);
        int wB = Math.Max(1, bw);
        int hB = Math.Max(1, bh);
        if (wA == 1 && hA == 1 && wB == 1 && hB == 1)
        {
            return CanSee(a, b);
        }

        for (int dya = 0; dya < hA; dya++)
        {
            for (int dxa = 0; dxa < wA; dxa++)
            {
                Cell ca = new(a.X + dxa, a.Y + dya, a.Floor);
                for (int dyb = 0; dyb < hB; dyb++)
                {
                    for (int dxb = 0; dxb < wB; dxb++)
                    {
                        Cell cb = new(b.X + dxb, b.Y + dyb, b.Floor);
                        if (CanSee(ca, cb))
                        {
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    /// <summary>The cells one step from <paramref name="cell"/>, straight steps first, followed by diagonal steps (when enabled) and cross-story links.</summary>
    public IEnumerable<Cell> Neighbours(Cell cell)
    {
        static IEnumerable<Cell> HorizontalNeighbours(CombatField field, Cell c)
        {
            (int Dx, int Dy)[] straight = [(1, 0), (-1, 0), (0, 1), (0, -1)];
            foreach ((int dx, int dy) in straight)
            {
                Cell next = new(c.X + dx, c.Y + dy, c.Floor);
                if (field.Contains(next))
                {
                    yield return next;
                }
            }

            if (field.Diagonal)
            {
                (int Dx, int Dy)[] diag = [(1, 1), (1, -1), (-1, 1), (-1, -1)];
                foreach ((int dx, int dy) in diag)
                {
                    Cell next = new(c.X + dx, c.Y + dy, c.Floor);
                    if (field.Contains(next))
                    {
                        yield return next;
                    }
                }
            }
        }

        if (_verticalLinks.Count == 0)
        {
            foreach (Cell n in HorizontalNeighbours(this, cell))
            {
                yield return n;
            }

            yield break;
        }

        HashSet<Cell> yielded = [];
        foreach (Cell n in HorizontalNeighbours(this, cell))
        {
            if (yielded.Add(n))
            {
                yield return n;
            }
        }

        if (_verticalLinks.TryGetValue(cell, out IReadOnlyList<Cell>? links))
        {
            for (int i = 0; i < links.Count; i++)
            {
                Cell linked = links[i];
                if (Contains(linked) && yielded.Add(linked))
                {
                    yield return linked;
                }
            }
        }
    }

    /// <summary>
    /// Dijkstra reachability from <paramref name="start"/> within <paramref name="budget"/> cell cost,
    /// honoring multi-cell footprints (<paramref name="width"/> x <paramref name="height"/>), directed edge barriers,
    /// and multi-story vertical links (#13375).
    /// </summary>
    public Dictionary<Cell, (int Cost, IReadOnlyList<Cell> Path)> ReachableWithin(
        Cell start,
        int budget,
        int width,
        int height,
        IReadOnlySet<Cell> blocked)
    {
        if (width <= 1 && height <= 1 && !HasMultiStory && _verticalLinks.Count == 0)
        {
            HashSet<GridCell> blockedGrid = blocked.Select(cell => (GridCell)cell).ToHashSet();
            Dictionary<GridCell, (int Cost, IReadOnlyList<GridCell> Path)> found = GridSearch.ReachableWithin(this, start, budget, blockedGrid);
            Dictionary<Cell, (int Cost, IReadOnlyList<Cell> Path)> fast = new(found.Count);
            foreach ((GridCell dest, (int cost, IReadOnlyList<GridCell> steps)) in found)
            {
                fast[dest] = (cost, steps.Select(step => (Cell)step).ToList());
            }

            return fast;
        }

        Dictionary<Cell, int> costs = new() { [start] = 0 };
        Dictionary<Cell, Cell> previous = [];
        PriorityQueue<Cell, int> queue = new();
        queue.Enqueue(start, 0);

        while (queue.TryDequeue(out Cell current, out int currentCost))
        {
            if (currentCost > costs[current])
            {
                continue;
            }

            foreach (Cell next in Neighbours(current))
            {
                if (!CanStepFootprint(current, next, width, height, blocked))
                {
                    continue;
                }

                int stepCost = FootprintCost(next, width, height);
                int total = currentCost + stepCost;
                if (total > budget)
                {
                    continue;
                }

                if (!costs.TryGetValue(next, out int best) || total < best)
                {
                    costs[next] = total;
                    previous[next] = current;
                    queue.Enqueue(next, total);
                }
            }
        }

        Dictionary<Cell, (int Cost, IReadOnlyList<Cell> Path)> result = new(costs.Count);
        foreach ((Cell dest, int cost) in costs)
        {
            List<Cell> path = [];
            Cell cursor = dest;
            while (cursor != start)
            {
                path.Add(cursor);
                cursor = previous[cursor];
            }

            path.Reverse();
            result[dest] = (cost, path);
        }

        return result;
    }

    /// <summary>Reverse Dijkstra costs to reach any cell in <paramref name="goals"/> for an actor of footprint <paramref name="width"/> x <paramref name="height"/>.</summary>
    public Dictionary<Cell, int> CostsToGoals(
        IEnumerable<Cell> goals,
        int width,
        int height,
        IReadOnlySet<Cell> blocked)
    {
        if (width <= 1 && height <= 1 && !HasMultiStory && _verticalLinks.Count == 0)
        {
            HashSet<GridCell> blockedGrid = blocked.Select(cell => (GridCell)cell).ToHashSet();
            return GridSearch.CostsToGoals(this, goals.Select(g => (GridCell)g), blockedGrid)
                .ToDictionary(entry => (Cell)entry.Key, entry => entry.Value);
        }

        Dictionary<Cell, int> costs = [];
        PriorityQueue<Cell, int> queue = new();
        foreach (Cell goal in goals)
        {
            if (CanOccupy(goal, width, height, blocked) && costs.TryAdd(goal, 0))
            {
                queue.Enqueue(goal, 0);
            }
        }

        while (queue.TryDequeue(out Cell current, out int currentCost))
        {
            if (currentCost > costs[current])
            {
                continue;
            }

            int enterCurrent = FootprintCost(current, width, height);
            foreach (Cell prev in Neighbours(current))
            {
                if (!CanStepFootprint(prev, current, width, height, blocked))
                {
                    continue;
                }

                int total = currentCost + enterCurrent;
                if (!costs.TryGetValue(prev, out int best) || total < best)
                {
                    costs[prev] = total;
                    queue.Enqueue(prev, total);
                }
            }
        }

        return costs;
    }

    /// <summary>Flood-fills all cells reachable from <paramref name="start"/> for an actor of footprint <paramref name="width"/> x <paramref name="height"/>.</summary>
    public HashSet<Cell> FloodFill(Cell start, int width, int height, IReadOnlySet<Cell> blocked)
    {
        if (width <= 1 && height <= 1 && !HasMultiStory && _verticalLinks.Count == 0)
        {
            HashSet<GridCell> blockedGrid = blocked.Select(cell => (GridCell)cell).ToHashSet();
            return GridSearch.FloodFill(this, start, blockedGrid).Select(c => (Cell)c).ToHashSet();
        }

        HashSet<Cell> visited = [start];
        Queue<Cell> queue = new();
        queue.Enqueue(start);
        while (queue.Count > 0)
        {
            Cell current = queue.Dequeue();
            foreach (Cell next in Neighbours(current))
            {
                if (!visited.Contains(next) && CanStepFootprint(current, next, width, height, blocked))
                {
                    visited.Add(next);
                    queue.Enqueue(next);
                }
            }
        }

        return visited;
    }

    /// <summary>
    /// Whether nothing between two cells blocks sight: checks 3D segment LOS across multi-story
    /// floors when present, and same-floor cell/edge occlusion otherwise.
    /// </summary>
    public bool CanSee(Cell from, Cell to)
    {
        if (from == to)
        {
            return true;
        }

        if (_canSee3D is not null && (HasMultiStory || from.Floor != 0 || to.Floor != 0))
        {
            if (!_canSee3D(from, to))
            {
                return false;
            }

            if (from.Floor != to.Floor)
            {
                return true;
            }
        }

        if (_fieldOpaqueCells.Count == 0
            && _blockedEdges.Count == 0
            && !_terrain.Values.Any(terrain => terrain.BlocksSight))
        {
            return true;
        }

        if (from.Floor == 0 && to.Floor == 0)
        {
            return GridSearch.CanSee(this, from, to);
        }

        return CanSeeSameFloor(from, to);
    }

    private bool CanSeeSameFloor(Cell from, Cell to)
    {
        int floor = from.Floor;
        int steps = Math.Max(Math.Abs(to.X - from.X), Math.Abs(to.Y - from.Y)) * 2;
        if (steps <= 0)
        {
            return true;
        }

        Cell prev = from;
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            int cx = (int)Math.Round(from.X + ((to.X - from.X) * t), MidpointRounding.AwayFromZero);
            int cy = (int)Math.Round(from.Y + ((to.Y - from.Y) * t), MidpointRounding.AwayFromZero);
            Cell cur = new(cx, cy, floor);
            if (cur == prev)
            {
                continue;
            }

            if (_blockedEdges.TryGetValue((prev, cur), out BlockedEdge edge) && edge.BlocksSight)
            {
                return false;
            }

            if (cur != to && ((_terrain.TryGetValue(cur, out Terrain? terrain) && terrain.BlocksSight) || _fieldOpaqueCells.Contains(cur)))
            {
                return false;
            }

            prev = cur;
        }

        return true;
    }

    /// <summary>
    /// Starting cells: side 0 from the left edge, side 1 from the right, each
    /// filling a column from the middle outward before moving one column in,
    /// passing over cells creatures can't stand in. When an anchor is given,
    /// it is preferred (including its story floor) and remaining members fill nearby cells.
    /// </summary>
    public IReadOnlyList<Cell> Deploy(
        int side,
        int count,
        Cell? anchor = null,
        ISet<Cell>? occupied = null,
        int footprintWidth = 1,
        int footprintHeight = 1)
    {
        if (count <= 0)
        {
            return [];
        }

        int fpW = Math.Max(1, footprintWidth);
        int fpH = Math.Max(1, footprintHeight);
        int preferredFloor = anchor?.Floor ?? 0;

        List<int> rows = Enumerable.Range(0, Height).OrderBy(row => Math.Abs(row * 2 - (Height - 1))).ThenBy(row => row).ToList();
        List<int> columns = Enumerable.Range(0, Width)
            .Select(column => side % 2 == 0 ? column + (side / 2) : Width - 1 - column - (side / 2))
            .Where(column => column >= 0 && column < Width)
            .Concat(Enumerable.Range(0, Width))
            .Distinct()
            .ToList();

        IEnumerable<Cell> candidates = HasMultiStory
            ? columns.SelectMany(x => rows.Select(y => new Cell(x, y, preferredFloor)))
                .Concat(AllCells().Where(c => c.Floor != preferredFloor))
            : columns.SelectMany(x => rows.Select(y => new Cell(x, y, 0)));

        IReadOnlySet<Cell>? blocked = occupied as IReadOnlySet<Cell> ?? (occupied is not null ? new HashSet<Cell>(occupied) : null);
        List<Cell> open = candidates
            .Where(cell => CanOccupy(cell, fpW, fpH, Zones ? null : blocked))
            .ToList();

        if (anchor is Cell starting)
        {
            open = open
                .OrderBy(cell => cell.Floor == starting.Floor ? 0 : 1)
                .ThenBy(cell => Distance(starting, cell))
                .ThenBy(cell => cell.Y)
                .ThenBy(cell => cell.X)
                .ToList();
        }

        if (Zones)
        {
            if (open.Count == 0)
            {
                throw DeploymentFailure(side, count, 0, zone: true);
            }

            Cell zone = anchor is Cell preferred && CanOccupy(preferred, fpW, fpH, null) ? preferred : open[0];
            return Enumerable.Repeat(zone, count).ToList();
        }

        List<Cell> cells = [];
        HashSet<Cell> localBlocked = occupied is not null ? new HashSet<Cell>(occupied) : [];
        foreach (Cell candidate in open)
        {
            if (cells.Count >= count)
            {
                break;
            }

            if (!CanOccupy(candidate, fpW, fpH, localBlocked))
            {
                continue;
            }

            cells.Add(candidate);
            for (int dy = 0; dy < fpH; dy++)
            {
                for (int dx = 0; dx < fpW; dx++)
                {
                    Cell occ = new(candidate.X + dx, candidate.Y + dy, candidate.Floor);
                    localBlocked.Add(occ);
                    occupied?.Add(occ);
                }
            }
        }

        if (cells.Count < count)
        {
            throw DeploymentFailure(side, count, cells.Count);
        }

        return cells;
    }

    private RuleFailure DeploymentFailure(int side, int count, int available, bool zone = false)
    {
        Definition owner = Encounter ?? Combat;
        string source = Encounter is null
            ? $"combat {Combat.QualifiedId}"
            : $"combat {Combat.QualifiedId} and encounter {Encounter.QualifiedId}";
        string path = Encounter is null ? "$.field" : "$.terrain";
        string message = zone
            ? $"{source} has no passable zone for side {side}; add a passable cell before deploying {count} participants."
            : $"{source} needs {count} distinct passable cells for side {side}, but only {available} remain; add passable cells or reduce the participants. Grid fields do not stack creatures.";
        return new RuleFailure(new ModuleDiagnostic("combat.deployment", message, owner.Module, owner.File, path));
    }

}
