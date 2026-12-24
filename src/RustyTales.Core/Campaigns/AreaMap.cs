using System.Globalization;
using System.Text;
using RustyTales.Kernel.Grids;

namespace RustyTales.Core.Campaigns;

/// <summary>What is on one side of a cell.</summary>
public enum Edge : byte
{
    Open,
    Wall,
    Door,

    /// <summary>A secret door: it remains hidden and blocks movement until discovered.</summary>
    Secret,

    /// <summary>An illusory wall: renders as stone until walked through, which reveals and opens the passage.</summary>
    Illusory,

    /// <summary>One-way passage passable moving north; solid wall from the north.</summary>
    OneWayNorth,

    /// <summary>One-way passage passable moving south; solid wall from the south.</summary>
    OneWaySouth,

    /// <summary>One-way passage passable moving east; solid wall from the east.</summary>
    OneWayEast,

    /// <summary>One-way passage passable moving west; solid wall from the west.</summary>
    OneWayWest,
}

/// <summary>Canonical string names for <see cref="Edge"/> values used in JSON definitions, expressions, and saves.</summary>
public static class EdgeNames
{
    public static IReadOnlyList<string> Names { get; } =
    [
        "open",
        "wall",
        "door",
        "secret",
        "illusory",
        "one_way_north",
        "one_way_south",
        "one_way_east",
        "one_way_west",
    ];

    public static string Name(Edge edge) => edge switch
    {
        Edge.Open => "open",
        Edge.Wall => "wall",
        Edge.Door => "door",
        Edge.Secret => "secret",
        Edge.Illusory => "illusory",
        Edge.OneWayNorth => "one_way_north",
        Edge.OneWaySouth => "one_way_south",
        Edge.OneWayEast => "one_way_east",
        Edge.OneWayWest => "one_way_west",
        _ => "wall",
    };

    public static bool TryParse(string? text, out Edge edge)
    {
        edge = Edge.Wall;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        switch (text.Trim().ToLowerInvariant())
        {
            case "open": edge = Edge.Open; return true;
            case "wall": edge = Edge.Wall; return true;
            case "door": edge = Edge.Door; return true;
            case "secret": edge = Edge.Secret; return true;
            case "illusory": edge = Edge.Illusory; return true;
            case "one_way_north": edge = Edge.OneWayNorth; return true;
            case "one_way_south": edge = Edge.OneWaySouth; return true;
            case "one_way_east": edge = Edge.OneWayEast; return true;
            case "one_way_west": edge = Edge.OneWayWest; return true;
            default: return false;
        }
    }
}

public enum Facing
{
    North,
    East,
    South,
    West,
}

/// <summary>A canonical edge of an area's cell grid. Shared edges have one key from either side.</summary>
public readonly record struct AreaEdge(int X, int Y, Facing Facing)
{
    public AreaEdge Canonical => Facing switch
    {
        Facing.South => new AreaEdge(X, Y + 1, Facing.North),
        Facing.East => new AreaEdge(X + 1, Y, Facing.West),
        _ => this,
    };

    public string Key
    {
        get
        {
            AreaEdge edge = Canonical;
            return $"{edge.X},{edge.Y},{Facings.Name(edge.Facing)}";
        }
    }

    /// <summary>Its key: the generated text would print <see cref="Canonical"/>, itself an edge, without end.</summary>
    public override string ToString() => Key;

    public static bool TryParse(string text, out AreaEdge edge)
    {
        edge = default;
        string[] parts = text.Split(',', StringSplitOptions.None);
        return parts.Length == 3
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y)
            && Facings.TryParse(parts[2], out Facing facing)
            && (edge = new AreaEdge(x, y, facing)).Key == text;
    }
}

public static class Facings
{
    public static IReadOnlyList<string> Names { get; } = ["north", "east", "south", "west"];

    public static bool TryParse(string text, out Facing facing)
    {
        (facing, bool known) = text switch
        {
            "north" => (Facing.North, true),
            "east" => (Facing.East, true),
            "south" => (Facing.South, true),
            "west" => (Facing.West, true),
            _ => (Facing.North, false),
        };
        return known;
    }

    public static string Name(Facing facing) => Names[(int)facing];

    public static Facing Turn(Facing facing, int quarterTurnsClockwise) => (Facing)(((int)facing + quarterTurnsClockwise % 4 + 4) % 4);

    public static Facing Opposite(Facing facing) => Turn(facing, 2);

    public static (int Dx, int Dy) Step(Facing facing)
    {
        return facing switch
        {
            Facing.North => (0, -1),
            Facing.East => (1, 0),
            Facing.South => (0, 1),
            _ => (-1, 0),
        };
    }
}

/// <summary>
/// An area's grid of cells with walls on cell edges, read from rows of text:
/// <c>+</c> corners, horizontal edges of two characters (<c>--</c> wall,
/// two spaces open, <c>DD</c> door, <c>SS</c> secret door) and vertical
/// edges of one (<c>|</c>, space, <c>D</c>, <c>S</c>). Cell interiors are two
/// characters the map ignores. x runs west to east, y north to south, from 0.
/// </summary>
public sealed class AreaMap : IGridTopology
{
    public const string FormatDescription =
        "rows of text: corners '+', horizontal edges of two characters ('--' wall, '  ' open, 'DD' door, 'SS' secret door, 'II' illusory wall, '^^' one-way north, 'vv' one-way south), " +
        "vertical edges of one ('|' wall, ' ' open, 'D' door, 'S' secret door, 'I' illusory wall, '>' one-way east, '<' one-way west), cell interiors of two characters (ignored). " +
        "Rows alternate between edge rows (\"+--+  +\") and cell rows (\"|  D  |\"), starting and ending with an edge row.";

    /// <summary>How high the walls on a cell's edges stand, in cells: where its ceiling is unless the area's renderer has its own.</summary>
    public const double WallHeight = 1;

    private readonly Edge[,]? _horizontal;
    private readonly Edge[,]? _vertical;
    private readonly Func<int, int, bool>? _livePassable;
    private readonly Func<int, int, bool>? _liveDoor;
    private readonly Func<int, int, Facing, int, int, Edge?>? _liveDirectionalEdge;
    private readonly Func<int, int, Facing, Edge>? _liveEdge;
    private readonly bool _openNorth;
    private readonly bool _openEast;
    private readonly bool _openSouth;
    private readonly bool _openWest;

    private AreaMap(int width, int height, bool wrap = false)
    {
        Width = width;
        Height = height;
        Wrap = wrap;
        _horizontal = new Edge[width, height + 1];
        _vertical = new Edge[width + 1, height];
    }

    private AreaMap(
        int width,
        int height,
        bool wrap,
        Func<int, int, bool> livePassable,
        Func<int, int, bool> liveDoor,
        bool openNorth,
        bool openEast,
        bool openSouth,
        bool openWest,
        Func<int, int, Facing, int, int, Edge?>? liveDirectionalEdge = null)
    {
        Width = width;
        Height = height;
        Wrap = wrap;
        _livePassable = livePassable;
        _liveDoor = liveDoor;
        _liveDirectionalEdge = liveDirectionalEdge;
        _openNorth = openNorth;
        _openEast = openEast;
        _openSouth = openSouth;
        _openWest = openWest;
    }

    private AreaMap(int width, int height, bool wrap, Func<int, int, Facing, Edge> liveEdge)
    {
        Width = width;
        Height = height;
        Wrap = wrap;
        _liveEdge = liveEdge;
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Whether crossing a passable outer border edge wraps toroidally to the opposite side.</summary>
    public bool Wrap { get; set; }

    public bool AllowsDiagonal => false;

    public bool Contains(int x, int y) => x >= 0 && y >= 0 && x < Width && y < Height;

    public bool Contains(GridCell cell) => Contains(cell.X, cell.Y);

    /// <summary>
    /// Resolves a directional one-way edge from the perspective of a mover or
    /// viewer facing <paramref name="facing"/>: passable as <see cref="Edge.Door"/>
    /// from its allowed direction and <see cref="Edge.Wall"/> from the opposite side.
    /// </summary>
    public static Edge EffectiveEdge(Edge edge, Facing facing) => edge switch
    {
        Edge.OneWayNorth => facing == Facing.North ? Edge.Door : Edge.Wall,
        Edge.OneWaySouth => facing == Facing.South ? Edge.Door : Edge.Wall,
        Edge.OneWayEast => facing == Facing.East ? Edge.Door : Edge.Wall,
        Edge.OneWayWest => facing == Facing.West ? Edge.Door : Edge.Wall,
        _ => edge,
    };

    /// <summary>Whether <paramref name="edge"/> is a one-way directional passage.</summary>
    public static bool IsOneWay(Edge edge) => edge is Edge.OneWayNorth or Edge.OneWaySouth or Edge.OneWayEast or Edge.OneWayWest;

    /// <summary>Computes the adjacent cell in <paramref name="facing"/>, wrapping toroidally when <see cref="Wrap"/> is true.</summary>
    public (int X, int Y) StepFrom(int x, int y, Facing facing)
    {
        (int dx, int dy) = Facings.Step(facing);
        int nx = x + dx;
        int ny = y + dy;
        if (Wrap)
        {
            nx = ((nx % Width) + Width) % Width;
            ny = ((ny % Height) + Height) % Height;
        }

        return (nx, ny);
    }

    public CellTraits TraitsAt(GridCell cell) => new(
        Passable: Contains(cell),
        MoveCost: 1,
        BlocksSight: false,
        IsDoor: false);

    public bool CanStep(GridCell from, GridCell to)
    {
        if (!Contains(from) || !Contains(to) || !TryStepFacing(from, to, out Facing facing))
        {
            return false;
        }

        return EffectiveEdge(EdgeOf(from.X, from.Y, facing), facing) is Edge.Open or Edge.Door;
    }

    public bool BlocksSightBetween(GridCell from, GridCell to)
    {
        if (!Contains(from) || !Contains(to) || !TryStepFacing(from, to, out Facing facing))
        {
            return true;
        }

        return EffectiveEdge(EdgeOf(from.X, from.Y, facing), facing) != Edge.Open;
    }

    private static bool TryStepFacing(GridCell from, GridCell to, out Facing facing)
    {
        int dx = to.X - from.X;
        int dy = to.Y - from.Y;
        if (dx == 0 && dy == -1)
        {
            facing = Facing.North;
            return true;
        }

        if (dx == 1 && dy == 0)
        {
            facing = Facing.East;
            return true;
        }

        if (dx == 0 && dy == 1)
        {
            facing = Facing.South;
            return true;
        }

        if (dx == -1 && dy == 0)
        {
            facing = Facing.West;
            return true;
        }

        facing = default;
        return false;
    }

    /// <summary>Whether a cell-side coordinate addresses an edge in this map, including the outer boundary.</summary>
    public bool ContainsEdge(int x, int y, Facing facing) => facing switch
    {
        Facing.North => x >= 0 && x < Width && y >= 0 && y <= Height,
        Facing.South => Contains(x, y),
        Facing.West => x >= 0 && x <= Width && y >= 0 && y < Height,
        _ => Contains(x, y),
    };

    /// <summary>The edge on the <paramref name="facing"/> side of cell (x, y).</summary>
    public Edge EdgeOf(int x, int y, Facing facing)
    {
        if (_liveEdge is not null)
        {
            return _liveEdge(x, y, facing);
        }

        if (_livePassable is not null)
        {
            return LivePassabilityEdge(x, y, facing);
        }

        return facing switch
        {
            Facing.North => _horizontal![x, y],
            Facing.South => _horizontal![x, y + 1],
            Facing.West => _vertical![x, y],
            _ => _vertical![x + 1, y],
        };
    }

    private Edge LivePassabilityEdge(int x, int y, Facing facing)
    {
        (int dx, int dy) = Facings.Step(facing);
        int nx = x + dx;
        int ny = y + dy;
        bool outOfBounds = nx < 0 || ny < 0 || nx >= Width || ny >= Height;
        if (outOfBounds)
        {
            if (!Wrap)
            {
                bool openBorder = facing switch
                {
                    Facing.North => _openNorth,
                    Facing.East => _openEast,
                    Facing.South => _openSouth,
                    _ => _openWest,
                };
                if (!openBorder || !_livePassable!(x, y))
                {
                    return Edge.Wall;
                }

                return _liveDoor!(x, y) ? Edge.Door : Edge.Open;
            }

            nx = ((nx % Width) + Width) % Width;
            ny = ((ny % Height) + Height) % Height;
        }

        if (!_livePassable!(x, y) || !_livePassable(nx, ny))
        {
            return Edge.Wall;
        }

        if (_liveDirectionalEdge?.Invoke(x, y, facing, nx, ny) is Edge directional)
        {
            return directional;
        }

        return (_liveDoor!(x, y) || _liveDoor(nx, ny)) ? Edge.Door : Edge.Open;
    }

    /// <summary>Returns a view of the map replacing effective edge kinds, used for player-discovered or opened edges.</summary>
    public AreaMap WithEdges(Func<int, int, Facing, Edge, Edge> replace)
    {
        if (_livePassable is not null || _liveEdge is not null)
        {
            return new AreaMap(Width, Height, Wrap, (x, y, facing) => replace(x, y, facing, EdgeOf(x, y, facing)));
        }

        AreaMap copy = new(Width, Height, Wrap);
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                foreach (Facing facing in Enum.GetValues<Facing>())
                {
                    copy.SetEdge(x, y, facing, replace(x, y, facing, EdgeOf(x, y, facing)));
                }
            }
        }

        return copy;
    }

    /// <summary>
    /// Creates an on-demand passability-backed <see cref="AreaMap"/> that evaluates edges in O(1)
    /// with zero per-cell array allocation, matching <see cref="FromPassability"/> identically.
    /// </summary>
    public static AreaMap FromPassabilityLive(
        int width,
        int height,
        Func<int, int, bool> isPassable,
        Func<int, int, bool> isDoor,
        bool wrap = false,
        bool openNorth = false,
        bool openEast = false,
        bool openSouth = false,
        bool openWest = false,
        Func<int, int, Facing, int, int, Edge?>? directionalEdge = null)
    {
        return new AreaMap(
            Math.Max(1, width),
            Math.Max(1, height),
            wrap,
            isPassable,
            isDoor,
            openNorth,
            openEast,
            openSouth,
            openWest,
            directionalEdge);
    }

    /// <summary>
    /// Builds an edge-wall map from per-cell passability and door predicates, used by
    /// tile-first 2D overhead areas so movement, doors, minimap, saves, and reachability
    /// reuse one shared topology owner.
    /// </summary>
    public static AreaMap FromPassability(
        int width,
        int height,
        Func<int, int, bool> isPassable,
        Func<int, int, bool> isDoor,
        bool wrap = false,
        bool openNorth = false,
        bool openEast = false,
        bool openSouth = false,
        bool openWest = false)
    {
        AreaMap map = new(Math.Max(1, width), Math.Max(1, height), wrap);
        Edge[,] horizontal = map._horizontal!;
        Edge[,] vertical = map._vertical!;
        for (int x = 0; x < map.Width; x++)
        {
            if (wrap)
            {
                Edge border = isPassable(x, 0) && isPassable(x, map.Height - 1)
                    ? ((isDoor(x, 0) || isDoor(x, map.Height - 1)) ? Edge.Door : Edge.Open)
                    : Edge.Wall;
                horizontal[x, 0] = border;
                horizontal[x, map.Height] = border;
            }
            else
            {
                horizontal[x, 0] = openNorth && isPassable(x, 0)
                    ? (isDoor(x, 0) ? Edge.Door : Edge.Open)
                    : Edge.Wall;
                horizontal[x, map.Height] = openSouth && isPassable(x, map.Height - 1)
                    ? (isDoor(x, map.Height - 1) ? Edge.Door : Edge.Open)
                    : Edge.Wall;
            }
        }

        for (int y = 0; y < map.Height; y++)
        {
            if (wrap)
            {
                Edge border = isPassable(0, y) && isPassable(map.Width - 1, y)
                    ? ((isDoor(0, y) || isDoor(map.Width - 1, y)) ? Edge.Door : Edge.Open)
                    : Edge.Wall;
                vertical[0, y] = border;
                vertical[map.Width, y] = border;
            }
            else
            {
                vertical[0, y] = openWest && isPassable(0, y)
                    ? (isDoor(0, y) ? Edge.Door : Edge.Open)
                    : Edge.Wall;
                vertical[map.Width, y] = openEast && isPassable(map.Width - 1, y)
                    ? (isDoor(map.Width - 1, y) ? Edge.Door : Edge.Open)
                    : Edge.Wall;
            }
        }

        for (int y = 0; y < map.Height; y++)
        {
            for (int x = 0; x < map.Width; x++)
            {
                bool passA = isPassable(x, y);
                bool doorA = passA && isDoor(x, y);
                if (x + 1 < map.Width)
                {
                    bool passB = isPassable(x + 1, y);
                    bool doorB = passB && isDoor(x + 1, y);
                    vertical[x + 1, y] = (!passA || !passB)
                        ? Edge.Wall
                        : (doorA || doorB) ? Edge.Door : Edge.Open;
                }

                if (y + 1 < map.Height)
                {
                    bool passB = isPassable(x, y + 1);
                    bool doorB = passB && isDoor(x, y + 1);
                    horizontal[x, y + 1] = (!passA || !passB)
                        ? Edge.Wall
                        : (doorA || doorB) ? Edge.Door : Edge.Open;
                }
            }
        }

        return map;
    }

    /// <summary>Parses map rows; problems are (row, column, message) with 1-based columns.</summary>
    public static AreaMap? Parse(IReadOnlyList<string> rows, List<(int Row, int Column, string Message)> problems)
    {
        if (rows.Count < 3 || rows.Count % 2 == 0)
        {
            problems.Add((0, 1, $"A map needs an odd number of rows, at least 3 (edge, cell, edge); it has {rows.Count}."));
            return null;
        }

        int length = rows[0].Length;
        if (length < 4 || (length - 1) % 3 != 0)
        {
            problems.Add((0, 1, $"Each row must be 1 + 3 × width characters long (\"+--+\" is one cell); row 0 is {length}."));
            return null;
        }

        for (int row = 1; row < rows.Count; row++)
        {
            if (rows[row].Length != length)
            {
                problems.Add((row, 1, $"Every row must be as long as row 0 ({length} characters); this one is {rows[row].Length}."));
            }
        }

        if (problems.Count > 0)
        {
            return null;
        }

        AreaMap map = new((length - 1) / 3, (rows.Count - 1) / 2);
        for (int row = 0; row < rows.Count; row++)
        {
            string text = rows[row];
            if (row % 2 == 0)
            {
                ParseEdgeRow(map, text, row, problems);
            }
            else
            {
                ParseCellRow(map, text, row, problems);
            }
        }

        return problems.Count > 0 ? null : map;
    }

    private static void ParseEdgeRow(AreaMap map, string text, int row, List<(int, int, string)> problems)
    {
        int y = row / 2;
        for (int x = 0; x <= map.Width; x++)
        {
            int corner = x * 3;
            if (text[corner] != '+')
            {
                problems.Add((row, corner + 1, $"Expected a corner '+' here but found '{text[corner]}'."));
            }

            if (x == map.Width)
            {
                break;
            }

            string edge = text.Substring(corner + 1, 2);
            Edge? parsed = edge switch
            {
                "--" => Edge.Wall,
                "  " => Edge.Open,
                "DD" => Edge.Door,
                "SS" => Edge.Secret,
                "II" => Edge.Illusory,
                "^^" => Edge.OneWayNorth,
                "vv" => Edge.OneWaySouth,
                _ => null,
            };
            if (parsed is null)
            {
                problems.Add((row, corner + 2, $"'{edge}' is not a horizontal edge. Use '--' wall, '  ' open, 'DD' door, 'SS' secret door, 'II' illusory wall, '^^' one-way north or 'vv' one-way south."));
            }
            else
            {
                map._horizontal![x, y] = parsed.Value;
            }
        }
    }

    private static void ParseCellRow(AreaMap map, string text, int row, List<(int, int, string)> problems)
    {
        int y = row / 2;
        for (int x = 0; x <= map.Width; x++)
        {
            int column = x * 3;
            Edge? parsed = text[column] switch
            {
                '|' => Edge.Wall,
                ' ' => Edge.Open,
                'D' => Edge.Door,
                'S' => Edge.Secret,
                'I' => Edge.Illusory,
                '>' => Edge.OneWayEast,
                '<' => Edge.OneWayWest,
                _ => null,
            };
            if (parsed is null)
            {
                problems.Add((row, column + 1, $"'{text[column]}' is not a vertical edge. Use '|' wall, ' ' open, 'D' door, 'S' secret door, 'I' illusory wall, '>' one-way east or '<' one-way west."));
            }
            else
            {
                map._vertical![x, y] = parsed.Value;
            }
        }
    }

    private void SetEdge(int x, int y, Facing facing, Edge edge)
    {
        switch (facing)
        {
            case Facing.North:
                _horizontal![x, y] = edge;
                break;
            case Facing.South:
                _horizontal![x, y + 1] = edge;
                break;
            case Facing.West:
                _vertical![x, y] = edge;
                break;
            default:
                _vertical![x + 1, y] = edge;
                break;
        }
    }

    private Edge HorizontalEdge(int x, int y) =>
        y < Height ? EdgeOf(x, y, Facing.North) : EdgeOf(x, Height - 1, Facing.South);

    private Edge VerticalEdge(int x, int y) =>
        x < Width ? EdgeOf(x, y, Facing.West) : EdgeOf(Width - 1, y, Facing.East);

    /// <summary>
    /// Draws the map in the same notation, with a two-character marker inside
    /// cells that have one. With <paramref name="playerView"/>, secret doors draw as walls.
    /// When <paramref name="revealed"/> is supplied, only cells in <paramref name="revealed"/>
    /// and edges bordering at least one revealed cell are drawn.
    /// </summary>
    public string Render(
        IReadOnlyDictionary<(int X, int Y), string> markers,
        bool playerView = false,
        IReadOnlySet<(int X, int Y)>? revealed = null)
    {
        return RenderRegion(0, 0, Width, Height, markers, playerView, revealed);
    }

    /// <summary>
    /// Draws a rectangular sub-window <c>[originX, originX + width) × [originY, originY + height)</c>
    /// of the map in the same notation, used by windowed minimaps on large continuous worlds.
    /// </summary>
    public string RenderRegion(
        int originX,
        int originY,
        int width,
        int height,
        IReadOnlyDictionary<(int X, int Y), string> markers,
        bool playerView = false,
        IReadOnlySet<(int X, int Y)>? revealed = null)
    {
        int x0 = Math.Clamp(originX, 0, Width);
        int y0 = Math.Clamp(originY, 0, Height);
        int x1 = Math.Clamp(originX + width, x0, Width);
        int y1 = Math.Clamp(originY + height, y0, Height);
        bool IsRevealed(int x, int y) => revealed is null || revealed.Contains((x, y));

        StringBuilder text = new();
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                text.Append('+');
                bool showHorizontal = revealed is null
                    || (y > y0 && IsRevealed(x, y - 1))
                    || (y < y1 && IsRevealed(x, y));
                text.Append(showHorizontal ? Horizontal(HorizontalEdge(x, y), playerView) : "  ");
            }

            text.Append('+').Append('\n');
            if (y == y1)
            {
                break;
            }

            for (int x = x0; x <= x1; x++)
            {
                bool showVertical = revealed is null
                    || (x > x0 && IsRevealed(x - 1, y))
                    || (x < x1 && IsRevealed(x, y));
                text.Append(showVertical ? Vertical(VerticalEdge(x, y), playerView) : ' ');
                if (x < x1)
                {
                    string marker = !IsRevealed(x, y) && playerView && revealed is not null
                        ? "??"
                        : IsRevealed(x, y) && markers.TryGetValue((x, y), out string? found)
                            ? found
                            : "  ";
                    text.Append(marker.PadRight(2)[..2]);
                }
            }

            text.Append('\n');
        }

        return text.ToString();
    }

    private static string Horizontal(Edge edge, bool playerView) => edge switch
    {
        Edge.Wall => "--",
        Edge.Door => "DD",
        Edge.Secret => playerView ? "--" : "SS",
        Edge.Illusory => playerView ? "--" : "II",
        Edge.OneWayNorth => playerView ? "--" : "^^",
        Edge.OneWaySouth => playerView ? "--" : "vv",
        _ => "  ",
    };

    private static char Vertical(Edge edge, bool playerView) => edge switch
    {
        Edge.Wall => '|',
        Edge.Door => 'D',
        Edge.Secret => playerView ? '|' : 'S',
        Edge.Illusory => playerView ? '|' : 'I',
        Edge.OneWayEast => playerView ? '|' : '>',
        Edge.OneWayWest => playerView ? '|' : '<',
        _ => ' ',
    };
}
