using System.Text.Json;
using RustyTales.Kernel.Grids;

namespace RustyTales.Kernel.Generation;

/// <summary>One of a generator's terrains: a name, its glyph, and whether it is solid.</summary>
public sealed record GenTerrain(string Name, char Glyph, bool Solid, int Index);

/// <summary>A named point a layer placed on the canvas, such as an entry or a room's centre, with optional emitted cell fields.</summary>
public sealed record GenFeature(string Kind, int X, int Y, JsonElement? Fields = null);

/// <summary>Axis-aligned room rectangle (in canvas cells, inclusive of perimeter walls) emitted by multi-room generator steps such as <c>room_grid</c>.</summary>
public sealed record GenRoomBounds(int X, int Y, int Width, int Height);

/// <summary>A prop entry chosen and placed on the canvas by a <c>place_props</c> generator step.</summary>
public sealed record GenPlacedProp(
    string PropSetId,
    string PropId,
    int X,
    int Y,
    int Turn,
    double YawDegrees,
    string Anchor,
    int FootprintWidth = 1,
    int FootprintDepth = 1,
    int Clearance = 0,
    int Spacing = 0);

/// <summary>What a layer left on the edge between two cells.</summary>
public enum GenEdge
{
    Open,
    Door,
    Wall,
    Secret,
    OneWayNorth,
    OneWaySouth,
    OneWayEast,
    OneWayWest,
}

/// <summary>
/// The working surface of a generator: terrain and region per cell, numeric
/// channels (fixed point, 0 to One), marks on edges and placed features. It is
/// a grid topology over its passable cells, so <see cref="GridSearch"/> works
/// on it as on an area. Locked cells (hand-made content a generator runs onto)
/// keep their terrain and region, and an edge between two locked cells keeps
/// its mark; features may still be placed on them.
/// </summary>
public sealed class GenCanvas : IGridTopology
{
    private readonly int[] _terrain;
    private readonly int[] _region;
    private readonly Dictionary<string, long[]> _channels;
    private readonly Dictionary<(int Cell, bool East), GenEdge> _edges;
    private readonly Dictionary<(int Cell, bool East), JsonElement> _edgeFields;
    private readonly List<GenFeature> _features;
    private readonly List<GenRoomBounds> _rooms;
    private readonly List<GenPlacedProp> _placedProps;
    private readonly bool[] _locked;
    private readonly Dictionary<string, decimal> _layerBudgets;
    private readonly Dictionary<string, int[]> _distances = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int[]> _unlockedDistances = new(StringComparer.Ordinal);
    private int[]? _regionSizes;

    public GenCanvas(int width, int height, IReadOnlyList<GenTerrain> terrains)
    {
        Width = width;
        Height = height;
        Terrains = terrains;
        _terrain = new int[width * height];
        _region = new int[width * height];
        _channels = new Dictionary<string, long[]>(StringComparer.Ordinal);
        _edges = [];
        _edgeFields = [];
        _features = [];
        _rooms = [];
        _placedProps = [];
        _locked = new bool[width * height];
        _layerBudgets = new Dictionary<string, decimal>(StringComparer.Ordinal);
    }

    private GenCanvas(GenCanvas other)
    {
        Width = other.Width;
        Height = other.Height;
        Terrains = other.Terrains;
        _terrain = (int[])other._terrain.Clone();
        _region = (int[])other._region.Clone();
        _channels = other._channels.ToDictionary(entry => entry.Key, entry => (long[])entry.Value.Clone(), StringComparer.Ordinal);
        _edges = new Dictionary<(int Cell, bool East), GenEdge>(other._edges);
        _edgeFields = new Dictionary<(int Cell, bool East), JsonElement>(other._edgeFields);
        _features = [.. other._features];
        _rooms = [.. other._rooms];
        _placedProps = [.. other._placedProps];
        _locked = (bool[])other._locked.Clone();
        _layerBudgets = new Dictionary<string, decimal>(other._layerBudgets, StringComparer.Ordinal);
        NextRegion = other.NextRegion;
        RegionWalls = other.RegionWalls;
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Whether unmarked boundaries between passable cells of different regions act as walls (true for first-person areas).</summary>
    public bool RegionWalls { get; set; }

    public IReadOnlyList<GenTerrain> Terrains { get; }

    public IReadOnlyList<GenFeature> Features => _features;

    /// <summary>Wall-inclusive room rectangles recorded by room-grid generator steps.</summary>
    public IReadOnlyList<GenRoomBounds> Rooms => _rooms;

    public void AddRoom(int x, int y, int width, int height) => _rooms.Add(new GenRoomBounds(x, y, width, height));

    /// <summary>Props placed on the canvas by <c>place_props</c> steps.</summary>
    public IReadOnlyList<GenPlacedProp> PlacedProps => _placedProps;

    public void AddPlacedProp(GenPlacedProp prop) => _placedProps.Add(prop);

    public IEnumerable<string> Channels => _channels.Keys.Order(StringComparer.Ordinal);

    /// <summary>Total budget spent by each budgeted placement layer, keyed by layer ID.</summary>
    public IReadOnlyDictionary<string, decimal> LayerBudgets => _layerBudgets;

    public void RecordBudget(string layerId, decimal spent) => _layerBudgets[layerId] = spent;

    public decimal BudgetSpent(string layerId) => _layerBudgets.GetValueOrDefault(layerId);

    /// <summary>The next unused region number; regions count from 1, and 0 is none.</summary>
    public int NextRegion { get; private set; } = 1;

    public bool AllowsDiagonal => false;

    public GenCanvas Copy() => new(this);

    public bool InBounds(int x, int y) => x >= 0 && y >= 0 && x < Width && y < Height;

    public GenTerrain TerrainAt(int x, int y) => Terrains[_terrain[Index(x, y)]];

    public bool IsLocked(int x, int y) => _locked[Index(x, y)];

    /// <summary>Locks a cell: later terrain and region writes to it do nothing.</summary>
    public void Lock(int x, int y) => _locked[Index(x, y)] = true;

    public void SetTerrain(int x, int y, GenTerrain terrain)
    {
        int index = Index(x, y);
        if (_locked[index])
        {
            return;
        }

        _terrain[index] = terrain.Index;
        if (terrain.Solid)
        {
            _region[index] = 0;
        }

        Changed();
    }

    public bool Passable(int x, int y) => !TerrainAt(x, y).Solid;

    public int RegionAt(int x, int y) => _region[Index(x, y)];

    public void SetRegion(int x, int y, int region)
    {
        if (_locked[Index(x, y)])
        {
            return;
        }

        _region[Index(x, y)] = region;
        Changed();
    }

    public int NewRegion() => NextRegion++;

    /// <summary>A channel's value at a cell (fixed point); 0 where nothing wrote it.</summary>
    public long ChannelAt(string channel, int x, int y) => _channels.TryGetValue(channel, out long[]? values) ? values[Index(x, y)] : 0;

    public void SetChannel(string channel, int x, int y, long value)
    {
        if (!_channels.TryGetValue(channel, out long[]? values))
        {
            values = new long[Width * Height];
            _channels[channel] = values;
        }

        values[Index(x, y)] = value;
    }

    public GenEdge? EdgeBetween(int ax, int ay, int bx, int by) => _edges.TryGetValue(EdgeKey(ax, ay, bx, by), out GenEdge edge) ? edge : null;

    /// <summary>Optional emitted fields attached to the marked edge between two neighbouring cells.</summary>
    public JsonElement? EdgeFieldsBetween(int ax, int ay, int bx, int by) => _edgeFields.TryGetValue(EdgeKey(ax, ay, bx, by), out JsonElement fields) ? fields : null;

    public void MarkEdge(int ax, int ay, int bx, int by, GenEdge edge, JsonElement? fields = null)
    {
        if (!IsLocked(ax, ay) || !IsLocked(bx, by))
        {
            (int Cell, bool East) key = EdgeKey(ax, ay, bx, by);
            _edges[key] = edge;
            if (fields is JsonElement given)
            {
                _edgeFields[key] = given.Clone();
            }
            else
            {
                _edgeFields.Remove(key);
            }

            Changed();
        }
    }

    /// <summary>Marks an edge whatever is locked: for reading hand-made content in.</summary>
    public void SetEdge(int ax, int ay, int bx, int by, GenEdge edge) => _edges[EdgeKey(ax, ay, bx, by)] = edge;

    /// <summary>Sets a cell's terrain and region whatever is locked: for reading hand-made content in.</summary>
    public void SetCell(int x, int y, GenTerrain terrain, int region)
    {
        _terrain[Index(x, y)] = terrain.Index;
        _region[Index(x, y)] = terrain.Solid ? 0 : region;
        NextRegion = Math.Max(NextRegion, region + 1);
        Changed();
    }

    public IEnumerable<((int X, int Y) A, (int X, int Y) B, GenEdge Edge)> MarkedEdges()
    {
        foreach (((int cell, bool east), GenEdge edge) in _edges.OrderBy(entry => entry.Key.Cell).ThenBy(entry => entry.Key.East))
        {
            int x = cell % Width;
            int y = cell / Width;
            yield return ((x, y), east ? (x + 1, y) : (x, y + 1), edge);
        }
    }

    public void AddFeature(string kind, int x, int y, JsonElement? fields = null)
    {
        _features.Add(new GenFeature(kind, x, y, fields?.Clone()));
        Changed();
    }

    public GenFeature? FeatureAt(int x, int y) => _features.FirstOrDefault(feature => feature.X == x && feature.Y == y);

    public int CountFeatures(string kind) => _features.Count(feature => feature.Kind == kind);

    public int CountCells(GenTerrain terrain) => _terrain.Count(index => index == terrain.Index);

    public int RegionCount() => _region.Where((region, index) => region > 0 && !Terrains[_terrain[index]].Solid).Distinct().Count();

    /// <summary>How many cells share this cell's region; 0 for a cell in no region.</summary>
    public int RegionSize(int x, int y)
    {
        int region = RegionAt(x, y);
        if (region == 0)
        {
            return 0;
        }

        if (_regionSizes is null || _regionSizes.Length < NextRegion)
        {
            _regionSizes = new int[NextRegion];
            foreach (int each in _region)
            {
                _regionSizes[each]++;
            }
        }

        return _regionSizes[region];
    }

    /// <summary>
    /// Steps over passable cells from this cell to the nearest feature of
    /// <paramref name="kind"/>; -1 when none can be reached.
    /// </summary>
    public int DistanceTo(string kind, int x, int y)
    {
        if (!_distances.TryGetValue(kind, out int[]? distances))
        {
            distances = new int[Width * Height];
            Array.Fill(distances, -1);
            Queue<int> frontier = new();
            foreach (GenFeature feature in _features.Where(feature => feature.Kind == kind))
            {
                int start = Index(feature.X, feature.Y);
                if (distances[start] < 0)
                {
                    distances[start] = 0;
                    frontier.Enqueue(start);
                }
            }

            while (frontier.Count > 0)
            {
                int current = frontier.Dequeue();
                int cx = current % Width;
                int cy = current / Width;
                foreach ((int nx, int ny) in Orthogonal(cx, cy))
                {
                    int next = Index(nx, ny);
                    if (distances[next] < 0 && Passable(nx, ny))
                    {
                        distances[next] = distances[current] + 1;
                        frontier.Enqueue(next);
                    }
                }
            }

            _distances[kind] = distances;
        }

        return distances[Index(x, y)];
    }

    /// <summary>
    /// Steps over passable cells from (<paramref name="x"/>, <paramref name="y"/>) to the nearest
    /// feature of <paramref name="kind"/> without crossing any wall, closed region boundary, or locked door;
    /// -1 when none can be reached without crossing a lock.
    /// </summary>
    public int DistanceUnlocked(string kind, int x, int y, Func<(int X, int Y), (int X, int Y), bool>? isLockedDoor)
    {
        if (!_unlockedDistances.TryGetValue(kind, out int[]? distances))
        {
            distances = new int[Width * Height];
            Array.Fill(distances, -1);
            Queue<int> frontier = new();
            foreach (GenFeature feature in _features.Where(feature => feature.Kind == kind))
            {
                if (!Passable(feature.X, feature.Y))
                {
                    continue;
                }

                int start = Index(feature.X, feature.Y);
                if (distances[start] < 0)
                {
                    distances[start] = 0;
                    frontier.Enqueue(start);
                }
            }

            while (frontier.Count > 0)
            {
                int current = frontier.Dequeue();
                int cx = current % Width;
                int cy = current / Width;
                foreach ((int nx, int ny) in Orthogonal(cx, cy))
                {
                    int next = Index(nx, ny);
                    if (distances[next] >= 0 || !Passable(nx, ny))
                    {
                        continue;
                    }

                    GenEdge? edge = EdgeBetween(cx, cy, nx, ny);
                    if (edge == GenEdge.Wall)
                    {
                        continue;
                    }

                    if (edge is null && RegionWalls && RegionAt(cx, cy) != RegionAt(nx, ny))
                    {
                        continue;
                    }

                    if (edge is GenEdge marked && IsOneWay(marked) && !AllowsDirection(marked, (cx, cy), (nx, ny)))
                    {
                        continue;
                    }

                    if (edge == GenEdge.Door && isLockedDoor is not null && isLockedDoor((cx, cy), (nx, ny)))
                    {
                        continue;
                    }

                    distances[next] = distances[current] + 1;
                    frontier.Enqueue(next);
                }
            }

            _unlockedDistances[kind] = distances;
        }

        return distances[Index(x, y)];
    }

    /// <summary>The in-bounds orthogonal neighbours of a cell: east, west, south, north.</summary>
    public IEnumerable<(int X, int Y)> Orthogonal(int x, int y)
    {
        if (x + 1 < Width)
        {
            yield return (x + 1, y);
        }

        if (x > 0)
        {
            yield return (x - 1, y);
        }

        if (y + 1 < Height)
        {
            yield return (x, y + 1);
        }

        if (y > 0)
        {
            yield return (x, y - 1);
        }
    }

    /// <summary>How many of a cell's eight neighbours have <paramref name="terrain"/>.</summary>
    public int Near(int x, int y, GenTerrain terrain)
    {
        int count = 0;
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                if ((dx != 0 || dy != 0) && InBounds(x + dx, y + dy) && _terrain[Index(x + dx, y + dy)] == terrain.Index)
                {
                    count++;
                }
            }
        }

        return count;
    }

    /// <summary>The canvas as rows of terrain glyphs.</summary>
    public List<string> GlyphRows()
    {
        List<string> rows = [];
        for (int y = 0; y < Height; y++)
        {
            char[] row = new char[Width];
            for (int x = 0; x < Width; x++)
            {
                row[x] = TerrainAt(x, y).Glyph;
            }

            rows.Add(new string(row));
        }

        return rows;
    }

    /// <summary>A channel as rows of digits, 0 (low) to 9 (high).</summary>
    public List<string> ChannelRows(string channel)
    {
        List<string> rows = [];
        for (int y = 0; y < Height; y++)
        {
            char[] row = new char[Width];
            for (int x = 0; x < Width; x++)
            {
                long value = Fixed.Clamp01(ChannelAt(channel, x, y));
                row[x] = (char)('0' + Math.Min(9, (int)(value * 10 / Fixed.One)));
            }

            rows.Add(new string(row));
        }

        return rows;
    }

    public bool Contains(GridCell cell) => InBounds(cell.X, cell.Y);

    public CellTraits TraitsAt(GridCell cell)
    {
        GenTerrain terrain = TerrainAt(cell.X, cell.Y);
        return new CellTraits(!terrain.Solid, 1, terrain.Solid, EdgeIsDoorAround(cell), terrain.Name);
    }

    /// <summary>Whether this passable cell has unobstructed line of sight to any placed feature of <paramref name="kind"/>.</summary>
    public bool HasLineOfSightTo(string kind, int x, int y)
    {
        if (!InBounds(x, y) || !Passable(x, y))
        {
            return false;
        }

        GridCell origin = new(x, y);
        foreach (GenFeature feature in _features)
        {
            if (feature.Kind == kind && Passable(feature.X, feature.Y) && GridSearch.CanSee(this, origin, new GridCell(feature.X, feature.Y)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The longest unobstructed cardinal sightline in cells from (<paramref name="x"/>, <paramref name="y"/>); 0 for a solid cell or one boxed in on every side.</summary>
    public int Sightline(int x, int y)
    {
        if (!InBounds(x, y) || !Passable(x, y))
        {
            return 0;
        }

        int longest = 0;
        foreach ((int dx, int dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
        {
            int steps = 0;
            int cx = x;
            int cy = y;
            while (true)
            {
                int nx = cx + dx;
                int ny = cy + dy;
                if (!InBounds(nx, ny) || !Passable(nx, ny) || BlocksSightBetween(new GridCell(cx, cy), new GridCell(nx, ny)))
                {
                    break;
                }

                steps++;
                (cx, cy) = (nx, ny);
            }

            if (steps > longest)
            {
                longest = steps;
            }
        }

        return longest;
    }

    public bool CanStep(GridCell from, GridCell to) => Passable(from.X, from.Y) && Passable(to.X, to.Y);

    public bool BlocksSightBetween(GridCell from, GridCell to)
    {
        if (!InBounds(from.X, from.Y) || !InBounds(to.X, to.Y) || Math.Abs(from.X - to.X) + Math.Abs(from.Y - to.Y) != 1)
        {
            return true;
        }

        if (!Passable(from.X, from.Y) || !Passable(to.X, to.Y))
        {
            return true;
        }

        return EdgeBetween(from.X, from.Y, to.X, to.Y) switch
        {
            GenEdge.Open => false,
            GenEdge.Wall or GenEdge.Door or GenEdge.Secret
                or GenEdge.OneWayNorth or GenEdge.OneWaySouth or GenEdge.OneWayEast or GenEdge.OneWayWest => true,
            _ => RegionWalls && RegionAt(from.X, from.Y) != RegionAt(to.X, to.Y),
        };
    }

    /// <summary>Whether <paramref name="edge"/> is one of the four directional one-way door edges.</summary>
    public static bool IsOneWay(GenEdge edge) =>
        edge is GenEdge.OneWayNorth or GenEdge.OneWaySouth or GenEdge.OneWayEast or GenEdge.OneWayWest;

    /// <summary>The directional one-way edge passable from <paramref name="from"/> into adjacent cell <paramref name="to"/>.</summary>
    public static GenEdge OneWayEdge((int X, int Y) from, (int X, int Y) to)
    {
        int dx = to.X - from.X;
        int dy = to.Y - from.Y;
        return (dx, dy) switch
        {
            (0, -1) => GenEdge.OneWayNorth,
            (0, 1) => GenEdge.OneWaySouth,
            (1, 0) => GenEdge.OneWayEast,
            (-1, 0) => GenEdge.OneWayWest,
            _ => throw new ArgumentException($"Cells ({from.X}, {from.Y}) and ({to.X}, {to.Y}) are not orthogonally adjacent."),
        };
    }

    /// <summary>Whether <paramref name="edge"/> permits moving from <paramref name="from"/> to adjacent cell <paramref name="to"/>.</summary>
    public static bool AllowsDirection(GenEdge edge, (int X, int Y) from, (int X, int Y) to) => edge switch
    {
        GenEdge.Wall => false,
        GenEdge.OneWayNorth => to.Y < from.Y,
        GenEdge.OneWaySouth => to.Y > from.Y,
        GenEdge.OneWayEast => to.X > from.X,
        GenEdge.OneWayWest => to.X < from.X,
        _ => true,
    };

    private bool EdgeIsDoorAround(GridCell cell) =>
        Orthogonal(cell.X, cell.Y).Any(next => EdgeBetween(cell.X, cell.Y, next.X, next.Y) == GenEdge.Door);

    private int Index(int x, int y) => (y * Width) + x;

    private (int Cell, bool East) EdgeKey(int ax, int ay, int bx, int by)
    {
        if (Math.Abs(ax - bx) + Math.Abs(ay - by) != 1)
        {
            throw new ArgumentException($"Cells ({ax}, {ay}) and ({bx}, {by}) don't share an edge.");
        }

        (int x, int y) = ax < bx || ay < by ? (ax, ay) : (bx, by);
        return (Index(x, y), ax != bx);
    }

    private void Changed()
    {
        _distances.Clear();
        _unlockedDistances.Clear();
        _regionSizes = null;
    }
}
