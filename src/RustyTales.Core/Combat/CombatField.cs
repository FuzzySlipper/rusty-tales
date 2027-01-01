using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Grids;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Combat;

/// <summary>A cell on a combat field: X across from the first side's edge, Y down.</summary>
public readonly record struct Cell(int X, int Y)
{
    public static implicit operator GridCell(Cell cell) => new(cell.X, cell.Y);

    public static implicit operator Cell(GridCell cell) => new(cell.X, cell.Y);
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
        Dictionary<(Cell From, Cell To), BlockedEdge>? blockedEdges = null)
    {
        Combat = combat;
        Encounter = encounter;
        Width = width;
        Height = height;
        Zones = zones;
        Diagonal = diagonal;
        _terrain = terrain;
        FigureScale = figureScale;
        _blockedEdges = blockedEdges ?? [];
    }

    /// <summary>The combat definition the field belongs to.</summary>
    public Definition Combat { get; }

    /// <summary>The encounter whose terrain was applied, when one supplied it.</summary>
    public Definition? Encounter { get; }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Uniform scale multiplier applied to combatant figures on this combat field (default 1.0).</summary>
    public float FigureScale { get; }

    /// <summary>Whether cells are shared zones rather than single-occupant grid squares.</summary>
    public bool Zones { get; }

    /// <summary>Whether a diagonal step counts as one (chebyshev) rather than not existing (manhattan).</summary>
    public bool Diagonal { get; }

    /// <summary>The cells that aren't open ground, and what is on them.</summary>
    public IReadOnlyDictionary<Cell, Terrain> Terrain => _terrain;

    /// <summary>Directed edge barriers between adjacent cells (thin walls, closed doors, steep cliffs).</summary>
    public IReadOnlyDictionary<(Cell From, Cell To), BlockedEdge> BlockedEdges => _blockedEdges;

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
        CombatField? field = Of(rules, pending.Combat, pending.Encounter, projected?.Terrain, projected?.Tilemap, projected?.BlockedEdges);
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
        IReadOnlyDictionary<(Cell From, Cell To), BlockedEdge>? blockedEdges = null)
    {
        ResolvedTilemap? tilemap = tilemapOverride;
        if (tilemap is null && encounter is not null && rules.EncounterTilemaps.TryGetValue(encounter, out ResolvedTilemap? encTm))
        {
            tilemap = encTm;
        }

        return Of(combat, encounter, tilemap, baseTerrain, blockedEdges);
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
        IReadOnlyDictionary<(Cell From, Cell To), BlockedEdge>? blockedEdges = null)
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

        return new CombatField(combat, encounter, width, height, zones, diagonal, terrain, figureScale, edges);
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

    public int Distance(Cell a, Cell b) => GridSearch.Distance(a, b, Diagonal);

    public bool Contains(Cell cell) => cell.X >= 0 && cell.Y >= 0 && cell.X < Width && cell.Y < Height;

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
    public bool Passable(Cell cell) => (!_terrain.TryGetValue(cell, out Terrain? terrain) || terrain.Passable) && !_fieldBlockedCells.Contains(cell);

    /// <summary>The movement it takes to enter the cell: 1 on open ground.</summary>
    public int Cost(Cell cell) => _terrain.TryGetValue(cell, out Terrain? terrain) ? terrain.Cost : 1;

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

    public bool CanStep(GridCell from, GridCell to)
    {
        if (!Contains(from) || !Contains(to) || !Passable(to))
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
            return !IsMovementBlockedBetween((Cell)from, (Cell)to);
        }

        if (!Diagonal || dx > 1 || dy > 1)
        {
            return false;
        }

        // Prevent cutting diagonally across an edge-blocked wall corner.
        if (_blockedEdges.Count > 0)
        {
            Cell start = (Cell)from;
            Cell end = (Cell)to;
            Cell cornerA = new(end.X, start.Y);
            Cell cornerB = new(start.X, end.Y);
            bool viaA = Contains(cornerA) && Passable(cornerA)
                && !IsMovementBlockedBetween(start, cornerA)
                && !IsMovementBlockedBetween(cornerA, end);
            bool viaB = Contains(cornerB) && Passable(cornerB)
                && !IsMovementBlockedBetween(start, cornerB)
                && !IsMovementBlockedBetween(cornerB, end);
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

    /// <summary>The cells one step from <paramref name="cell"/>, straight steps first.</summary>
    public IEnumerable<Cell> Neighbours(Cell cell) => GridSearch.Neighbours(this, cell).Select(next => (Cell)next);

    /// <summary>
    /// Whether nothing between two cells blocks sight: no cell on the straight
    /// line from centre to centre (looked at every half cell), other than the
    /// two ends, has terrain that blocks it. Where the line runs exactly
    /// between cells, it is blocked only if all of them block.
    /// </summary>
    public bool CanSee(Cell from, Cell to)
    {
        if (_fieldOpaqueCells.Count == 0
            && _blockedEdges.Count == 0
            && !_terrain.Values.Any(terrain => terrain.BlocksSight))
        {
            return true;
        }

        return GridSearch.CanSee(this, from, to);
    }

    /// <summary>
    /// Starting cells: side 0 from the left edge, side 1 from the right, each
    /// filling a column from the middle outward before moving one column in,
    /// passing over cells creatures can't stand in. When an anchor is given,
    /// it is preferred and the remaining members fill nearby cells. A caller
    /// may pass a reservation set shared by all sides; selected grid cells are
    /// added to it so single-occupant fields never overlap deployments.
    /// </summary>
    public IReadOnlyList<Cell> Deploy(int side, int count, Cell? anchor = null, ISet<Cell>? occupied = null)
    {
        if (count <= 0)
        {
            return [];
        }

        List<int> rows = Enumerable.Range(0, Height).OrderBy(row => Math.Abs(row * 2 - (Height - 1))).ThenBy(row => row).ToList();
        // The first two sides start at opposite edges. Later sides retain that
        // inward preference, then visit any columns the offset skipped so a
        // multi-sided fight can use every remaining passable cell.
        List<int> columns = Enumerable.Range(0, Width)
            .Select(column => side % 2 == 0 ? column + (side / 2) : Width - 1 - column - (side / 2))
            .Where(column => column >= 0 && column < Width)
            .Concat(Enumerable.Range(0, Width))
            .Distinct()
            .ToList();
        List<Cell> open = columns
            .SelectMany(x => rows.Select(y => new Cell(x, y)))
            .Where(Passable)
            .Where(cell => Zones || occupied is null || !occupied.Contains(cell))
            .ToList();

        if (anchor is Cell starting)
        {
            open = open
                .OrderBy(cell => Distance(starting, cell))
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

            Cell zone = anchor is Cell preferred && Contains(preferred) && Passable(preferred) ? preferred : open[0];
            return Enumerable.Repeat(zone, count).ToList();
        }

        if (open.Count < count)
        {
            throw DeploymentFailure(side, count, open.Count);
        }

        List<Cell> cells = open.Take(count).ToList();
        if (occupied is not null)
        {
            foreach (Cell cell in cells)
            {
                occupied.Add(cell);
            }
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
