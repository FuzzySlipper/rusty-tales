using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Campaigns;

/// <summary>What a cell's voxels are: open, solid rock, a floor sloping up toward one side, or a diagonal wall with one half open.</summary>
public enum VoxelShape
{
    Open,
    Solid,
    Slope,
    Diagonal,
}

/// <summary>The corner a diagonal cell's open half lies in.</summary>
public enum VoxelCorner
{
    NorthEast,
    NorthWest,
    SouthEast,
    SouthWest,
}

/// <summary>
/// One cell's voxel profile: its shape, its floor and ceiling in voxels above
/// the area's base, and the surfaces its floor, ceiling and walls wear.
/// </summary>
/// <param name="Rises">For a slope: the side the floor rises toward.</param>
/// <param name="Rise">For a slope: how many voxels the floor climbs across the cell.</param>
/// <param name="Open">For a diagonal: the corner of the open half.</param>
public sealed record VoxelProfile(
    VoxelShape Shape,
    int Floor,
    int Ceiling,
    Facing Rises,
    int Rise,
    VoxelCorner Open,
    string WallSurface,
    string FloorSurface,
    string CeilingSurface)
{
    /// <summary>The style of the area's kit that dresses the cell; on a solid cell, the walls it shows to rooms.</summary>
    public string? Style { get; init; }

    /// <summary>Optional zone/theme/tileset default door leaf surface for doors touching this cell.</summary>
    public string? DoorSurface { get; init; }

    /// <summary>Optional zone/tileset default doorway jamb/lintel surface for doors touching this cell.</summary>
    public string? DoorJambSurface { get; init; }

    /// <summary>Optional zone/tileset default door opening animation for doors touching this cell.</summary>
    public string? DoorMotion { get; init; }

    /// <summary>When true in an area with <c>area.sky</c>, omits the ceiling slab and ceiling dressing on this cell (#12869).</summary>
    public bool Sky { get; init; }

    /// <summary>The floor's height in voxels at (u, v) inside the cell, each from 0 (west, north) to 1 (east, south).</summary>
    public double FloorAt(double u, double v)
    {
        if (Shape != VoxelShape.Slope)
        {
            return Floor;
        }

        double toward = Rises switch
        {
            Facing.North => 1 - v,
            Facing.South => v,
            Facing.East => u,
            _ => 1 - u,
        };
        return Floor + (Rise * Math.Clamp(toward, 0, 1));
    }

    /// <summary>Whether (u, v) inside a diagonal cell is in its solid half.</summary>
    public bool SolidAt(double u, double v)
    {
        return Shape switch
        {
            VoxelShape.Solid => true,
            VoxelShape.Diagonal => Open switch
            {
                VoxelCorner.NorthEast => u < v,
                VoxelCorner.SouthWest => u > v,
                VoxelCorner.NorthWest => u + v > 1,
                _ => u + v < 1,
            },
            _ => false,
        };
    }
}

/// <summary>
/// A signed-density sculpting brush applied over a voxel spatial session (either authored statically
/// in <c>area.voxels.brushes</c> or persisted at runtime via <c>sculpt_voxels</c> / <c>carve_voxels</c>).
/// Coordinates are in Tales world cells: X east, Y south, Z up (0 = area base).
/// </summary>
public sealed record VoxelDensityBrush(
    string Shape,
    string Operation,
    double CenterX,
    double CenterY,
    double CenterZ,
    double Radius,
    double MinX,
    double MinY,
    double MinZ,
    double MaxX,
    double MaxY,
    double MaxZ,
    string? Surface,
    double Strength);

/// <summary>One round cut, in cells' widths: X east, Y south, Z up.</summary>
public readonly record struct VoxelCarve(string Area, double X, double Y, double Z, double Radius);

/// <summary>One box of a voxel prop, in cells' widths from the middle of its cell at the floor (or down from the ceiling): X east, Y south, Z up. Without a surface it cuts.</summary>
public readonly record struct VoxelPropBox(double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ, string? Surface);

/// <summary>
/// A kit's piece an area puts on a wall itself: on the <paramref name="Side"/> of a cell, its bottom
/// <paramref name="Height"/> of the kit's voxels above the floor.
/// </summary>
/// <param name="TellsBreak">Whether it names an event that runs when it breaks.</param>
public sealed record VoxelPlacedPiece(string Id, string Piece, int X, int Y, Facing Side, int Height, bool TellsBreak = false);

/// <summary>The light every prop of a shape gives, and where it shines from, in cells' widths as the shape's boxes have them.</summary>
public sealed record VoxelPropLight(double East, double South, double Up, VoxelPieceLight Light);

/// <summary>A voxel prop standing in a cell, or hanging from its ceiling. <paramref name="TellsBreak"/>: it names an event that runs when it breaks.</summary>
public sealed record VoxelProp(
    string Shape,
    int X,
    int Y,
    int Turn,
    IReadOnlyList<VoxelPropBox> Boxes,
    bool TellsBreak,
    bool Hangs = false,
    VoxelPropLight? Light = null,
    int SourceIndex = -1,
    bool Breakable = true,
    string? OnBreakEventId = null,
    string? ExplicitId = null);

/// <summary>A placed <c>.cubeobject</c> furniture or breakable prop in <c>area.voxels.objects</c> or resolved from <c>area.voxels.props</c>.</summary>
public sealed record VoxelPlacedObject(
    string Id,
    string AssetId,
    int Index,
    int? CellX,
    int? CellY,
    (double X, double Y, double Z)? Pos,
    (double X, double Y, double Z) Offset,
    double YawDegrees,
    double Scale,
    bool Loose,
    bool Breakable,
    IReadOnlyDictionary<string, string>? Materials,
    bool TellsBreak,
    string SourceList = "objects",
    string? OnBreakEventId = null);

/// <summary>A static unbreakable <c>.glb</c> mesh prop placed in <c>area.voxels.meshes</c> or resolved from <c>area.voxels.props</c>.</summary>
public sealed record VoxelPlacedMesh(
    string Id,
    string AssetId,
    int Index,
    int? CellX,
    int? CellY,
    (double X, double Y, double Z)? Pos,
    (double X, double Y, double Z) Offset,
    double YawDegrees,
    double Scale,
    bool Hangs = false,
    bool Solid = true,
    (double W, double D, double H) Collider = default);

/// <summary>
/// An area's <c>voxels</c> block, read: how the voxel renderer builds the
/// area's cells from voxels, and the floor height the party and figures stand
/// on. It is presentation only; the logical grid (the area's map) still says
/// where the party may go. Heights are in voxels (<see cref="Resolution"/> to
/// a cell's width); <see cref="CellSize"/> is how many metres a cell is, which
/// turns the metre-valued fields (eye height, surface sizes) into cells.
/// </summary>
public sealed class AreaVoxels
{
    public const string Default = ".";

    private readonly VoxelProfile[,] _cells;

    private AreaVoxels(
        string surfaces,
        int resolution,
        int detail,
        double cellSize,
        double eyeHeight,
        int wallThickness,
        int doorHeight,
        string doorSurface,
        string doorMotion,
        string surfaceMode,
        float vertexOcclusion,
        IReadOnlyList<VoxelDensityBrush> brushes,
        bool breakable,
        IReadOnlyList<VoxelProp> props,
        VoxelProfile[,] cells)
    {
        Surfaces = surfaces;
        Resolution = resolution;
        Detail = detail;
        CellSize = cellSize;
        EyeHeight = eyeHeight;
        WallThickness = wallThickness;
        DoorHeight = doorHeight;
        DoorSurface = doorSurface;
        DoorMotion = doorMotion;
        SurfaceMode = surfaceMode;
        VertexOcclusion = vertexOcclusion;
        Brushes = brushes;
        Breakable = breakable;
        Props = props;
        _cells = cells;
    }

    /// <summary>The surface set's qualified ID.</summary>
    public string Surfaces { get; }

    /// <summary>Voxels across one cell, after <see cref="Detail"/>.</summary>
    public int Resolution { get; }

    /// <summary>How many of these voxels one authored voxel is across. Authored heights and radii are in authored voxels.</summary>
    public int Detail { get; }

    /// <summary>Metres across one cell.</summary>
    public double CellSize { get; }

    /// <summary>The first-person eye above the floor, in metres.</summary>
    public double EyeHeight { get; }

    /// <summary>Voxels an edge wall reaches into each cell it bounds.</summary>
    public int WallThickness { get; }

    /// <summary>Voxels a closed door stands above the floor; wall fills above it.</summary>
    public int DoorHeight { get; }

    public string DoorSurface { get; }

    /// <summary>What solid parts are made of behind their faces; null for each part's own surface.</summary>
    public string? InsideSurface { get; private init; }

    /// <summary>How voxel map doors animate when opened: <c>"swing"</c> (hinged 90 deg, default), <c>"slide"</c> (recess into jamb), <c>"lift"</c> (into the wall over it), or <c>"none"</c>.</summary>
    public string DoorMotion { get; }

    /// <summary>Default surface reconstruction mode for the area: <c>"greedy_cubes"</c> (default), <c>"dual_contouring"</c>, or <c>"marching_cubes"</c>.</summary>
    public string SurfaceMode { get; }

    /// <summary>Vertex ambient occlusion strength for reconstructed surfaces (0..1; 0 disables it).</summary>
    public float VertexOcclusion { get; }

    /// <summary>Static signed-density sculpting brushes applied after building the area's discrete voxels.</summary>
    public IReadOnlyList<VoxelDensityBrush> Brushes { get; }

    /// <summary>Whether walls and props stop bodies as the voxels they are, and fall when nothing holds them.</summary>
    public bool Breakable { get; }

    /// <summary>The props made of voxels.</summary>
    public IReadOnlyList<VoxelProp> Props { get; }

    private IReadOnlyList<VoxelPropLamp>? _propLamps;

    /// <summary>The lamps among them.</summary>
    public IReadOnlyList<VoxelPropLamp> PropLamps => _propLamps ??= VoxelProps.LampsOf(this);

    /// <summary>The kit whose styles dress the area, as it is written, or null for plain walls.</summary>
    public string? Kit { get; private init; }

    /// <summary>Whether the area is dressed by any voxel kit, kit composition, or kit-backed voxel tileset.</summary>
    public bool HasKit { get; private init; }

    /// <summary>Optional default doorway jamb surface supplied by the area's <c>voxel_tileset</c>.</summary>
    public string? DefaultJambSurface { get; private init; }

    /// <summary>The kit's pieces the area puts on its walls itself.</summary>
    public IReadOnlyList<VoxelPlacedPiece> Pieces { get; private init; } = [];

    /// <summary>The small-cube <c>.cubeobject</c> furniture and breakable props placed in <c>area.voxels.objects</c> or resolved from <c>prop_set</c> entries.</summary>
    public IReadOnlyList<VoxelPlacedObject> Objects { get; private init; } = [];

    /// <summary>Static unbreakable <c>.glb</c> mesh props placed in <c>area.voxels.meshes</c> or resolved from <c>prop_set</c> entries.</summary>
    public IReadOnlyList<VoxelPlacedMesh> Meshes { get; private init; } = [];

    /// <summary>Whether the owning area declares an <c>area.sky</c> backdrop.</summary>
    public bool AreaHasSky { get; private init; }

    /// <summary>True when at least one profile in <c>voxels.profiles</c> sets <c>sky: true</c> (mixed indoor/outdoor mode, #12869).</summary>
    public bool HasPerProfileSky { get; private init; }

    /// <summary>
    /// Whether cell (<paramref name="cx"/>, <paramref name="cy"/>) is open overhead (no ceiling slab or ceiling dressing).
    /// When <paramref name="forceOpenAll"/> is true (overhead/isometric camera), every cell is open.
    /// Otherwise, when <paramref name="areaSky"/> is true: if any profile sets <c>sky: true</c>, only cells wearing a
    /// <see cref="VoxelProfile.Sky"/> profile are open; if no profile sets <c>sky: true</c>, the whole area is open-air.
    /// </summary>
    public bool IsSkyAt(int cx, int cy, bool areaSky, bool forceOpenAll = false)
    {
        if (forceOpenAll)
        {
            return true;
        }

        if (!areaSky)
        {
            return false;
        }

        return !HasPerProfileSky || _cells[cx, cy].Sky;
    }

    private HashSet<(int X, int Y, int Z)>? _unbreakablePropVoxels;
    private bool _unbreakablePropVoxelsBuilt;

    public int Width => _cells.GetLength(0);

    public int Height => _cells.GetLength(1);

    public VoxelProfile At(int x, int y) => _cells[x, y];

    private (int[,] Floor, int[,] Cap)? _breakableHolds;

    /// <summary>For each map cell, the height its floor holds to and the height its ceiling begins at, in voxels (outer cells are fully protected).</summary>
    public (int[,] Floor, int[,] Cap) BreakableHolds()
    {
        if (_breakableHolds is { } cached)
        {
            return cached;
        }

        int[,] floor = new int[Width, Height];
        int[,] cap = new int[Width, Height];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                VoxelProfile cell = _cells[x, y];
                bool outer = x == 0 || y == 0 || x == Width - 1 || y == Height - 1;
                if (outer)
                {
                    floor[x, y] = int.MaxValue;
                    cap[x, y] = int.MaxValue;
                    continue;
                }

                floor[x, y] = cell.Floor;
                if (IsSkyAt(x, y, AreaHasSky))
                {
                    cap[x, y] = int.MaxValue;
                    continue;
                }

                int lowest = cell.Shape == VoxelShape.Solid ? int.MaxValue : cell.Ceiling;
                if (cell.Shape == VoxelShape.Solid)
                {
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            VoxelProfile beside = _cells[x + dx, y + dy];
                            if (beside.Shape != VoxelShape.Solid && !IsSkyAt(x + dx, y + dy, AreaHasSky))
                            {
                                lowest = Math.Min(lowest, beside.Ceiling);
                            }
                        }
                    }
                }

                cap[x, y] = lowest == int.MaxValue ? cell.Ceiling : lowest;
            }
        }

        _breakableHolds = (floor, cap);
        return (floor, cap);
    }

    /// <summary>Whether a voxel in a breakable area never breaks: the floor, what is at or over the ceiling, and the area's outer cells.</summary>
    public bool IsBreakableProtected(int x, int y, int z)
    {
        int cx = x / Resolution;
        int cz = z / Resolution;
        if (x < 0 || z < 0 || cx >= Width || cz >= Height)
        {
            return true;
        }

        (int[,] floor, int[,] cap) = BreakableHolds();
        if (y < floor[cx, cz] || y >= cap[cx, cz])
        {
            return true;
        }

        if (!_unbreakablePropVoxelsBuilt)
        {
            HashSet<(int X, int Y, int Z)>? unbreakable = null;
            foreach (VoxelProp prop in Props)
            {
                if (!prop.Breakable)
                {
                    unbreakable ??= [];
                    foreach ((int X, int Y, int Z) place in VoxelProps.PlacesOf(this, prop).Keys)
                    {
                        unbreakable.Add(place);
                    }
                }
            }

            _unbreakablePropVoxels = unbreakable;
            _unbreakablePropVoxelsBuilt = true;
        }

        return _unbreakablePropVoxels is not null && _unbreakablePropVoxels.Contains((x, y, z));
    }

    /// <summary>The floor under the point (x, y) in cells (a cell's centre is x + 0.5), in cells above the area's base.</summary>
    public float GroundAt(float x, float y)
    {
        int cellX = Math.Clamp((int)MathF.Floor(x), 0, Width - 1);
        int cellY = Math.Clamp((int)MathF.Floor(y), 0, Height - 1);
        double floor = _cells[cellX, cellY].FloorAt(x - cellX, y - cellY);
        return (float)(floor / Resolution);
    }

    /// <summary>The eye height in cells.</summary>
    public float EyeHeightInCells => (float)(EyeHeight / CellSize);

    /// <summary>Resolves an optional zone/theme/tileset door leaf surface override for <paramref name="edge"/> from its flanking cells, or null to use the area default.</summary>
    public string? ZoneDoorSurfaceAt(AreaMap map, AreaEdge edge) =>
        CellDoorSetting(map, edge, static cell => cell.DoorSurface);

    /// <summary>Resolves the default door leaf surface for <paramref name="edge"/> from its flanking cells' theme/tileset overrides, falling back to <see cref="DoorSurface"/>.</summary>
    public string DoorSurfaceAt(AreaMap map, AreaEdge edge) =>
        ZoneDoorSurfaceAt(map, edge) ?? DoorSurface;

    /// <summary>Resolves the default doorway jamb/lintel surface for <paramref name="edge"/> from its flanking cells' tileset overrides, falling back to <see cref="DefaultJambSurface"/>.</summary>
    public string? DoorJambSurfaceAt(AreaMap map, AreaEdge edge) =>
        CellDoorSetting(map, edge, static cell => cell.DoorJambSurface) ?? DefaultJambSurface;

    /// <summary>Resolves the default door motion for <paramref name="edge"/> from its flanking cells' tileset overrides, falling back to <see cref="DoorMotion"/>.</summary>
    public string DoorMotionAt(AreaMap map, AreaEdge edge) =>
        CellDoorSetting(map, edge, static cell => cell.DoorMotion) ?? DoorMotion;

    private string? CellDoorSetting(AreaMap map, AreaEdge edge, Func<VoxelProfile, string?> select)
    {
        AreaEdge canonical = edge.Canonical;
        (int X, int Y)[] sides = [(canonical.X, canonical.Y), map.StepFrom(canonical.X, canonical.Y, canonical.Facing)];
        foreach ((int x, int y) in sides)
        {
            if (x >= 0 && y >= 0 && x < Width && y < Height)
            {
                VoxelProfile cell = _cells[x, y];
                if (cell.Shape != VoxelShape.Solid && select(cell) is string setting)
                {
                    return setting;
                }
            }
        }

        return null;
    }

    /// <summary>Reads <paramref name="area"/>'s checked <c>voxels</c> block over a <paramref name="width"/> by <paramref name="height"/> map.</summary>
    public static AreaVoxels Read(Definition area, string surfacesId, int width, int height)
    {
        // An area is asked for by one or two surface sets and its one size, so its readings stay with its definition.
        ConcurrentDictionary<(string, int, int), AreaVoxels> read = Readings.GetValue(area, static _ => new());
        return read.GetOrAdd((surfacesId, width, height), static (key, from) => Parse(from, key.Item1, key.Item2, key.Item3, null), area);
    }

    /// <summary>Reads <paramref name="area"/>'s checked <c>voxels</c> block using <paramref name="definitions"/> to resolve <c>tileset</c>, <c>tilesets</c>, <c>kits</c>, and named <c>themes</c>.</summary>
    public static AreaVoxels Read(IDefinitionLookup definitions, Definition area, int width, int height)
    {
        Definition surfaceSet = VoxelAreaResolver.SurfaceSetOf(definitions, area)!;
        ConcurrentDictionary<(string, int, int), AreaVoxels> read = ResolvedReadings.GetValue(area, static _ => new());
        return read.GetOrAdd(
            (surfaceSet.QualifiedId, width, height),
            static (key, state) => Parse(state.Area, key.Item1, key.Item2, key.Item3, state.Definitions),
            (Area: area, Definitions: definitions));
    }

    private static readonly ConditionalWeakTable<Definition, ConcurrentDictionary<(string, int, int), AreaVoxels>> Readings = [];

    private static readonly ConditionalWeakTable<Definition, ConcurrentDictionary<(string, int, int), AreaVoxels>> ResolvedReadings = [];

    private static AreaVoxels Parse(Definition area, string surfacesId, int width, int height, IDefinitionLookup? definitions)
    {
        JsonElement voxels = area.Json.GetProperty("voxels");
        VoxelKit? kit = definitions is not null ? VoxelAreaResolver.EffectiveKitOf(definitions, area) : null;
        VoxelTileset? defaultTileset = definitions is not null && definitions.TryReferenceValue(area, "$.voxels.tileset") is Definition tsDef
            ? VoxelTileset.Read(definitions, tsDef)
            : null;
        Definition? surfaceSetDef = definitions is not null ? VoxelAreaResolver.SurfaceSetOf(definitions, area) : null;
        string? firstSurface = surfaceSetDef is not null && surfaceSetDef.Json.TryGetProperty("surfaces", out JsonElement setSurfaces)
            ? setSurfaces.EnumerateObject().Select(entry => entry.Name).FirstOrDefault()
            : null;

        // Heights are authored in voxels of the authored resolution; detail only
        // splits those voxels, so everything below is counted in the finer ones.
        int authoredResolution = Integer(voxels, "resolution", defaultTileset?.Resolution ?? 8);
        int detail = Math.Max(1, Integer(voxels, "detail", 1));
        int resolution = authoredResolution * detail;
        double cellSize = Number(voxels, "cell_size", defaultTileset?.CellSize ?? 3);
        int authoredCeiling = Integer(voxels, "ceiling", defaultTileset is not null
            ? Math.Max(1, (int)Math.Round(defaultTileset.Height * authoredResolution / cellSize))
            : authoredResolution);
        int ceiling = authoredCeiling * detail;

        string? areaThemeName = Text(voxels, "theme");
        string? areaRole = Text(voxels, "role");
        VoxelTheme? areaTheme = areaThemeName is not null && kit is not null ? kit.Themes.GetValueOrDefault(areaThemeName) : null;

        string wall = Text(voxels, "walls") ?? areaTheme?.Surfaces.Walls ?? defaultTileset?.WallSurface ?? firstSurface ?? "";
        string floor = Text(voxels, "floors") ?? areaTheme?.Surfaces.Floors ?? defaultTileset?.FloorSurface ?? wall;
        string ceilingSurface = Text(voxels, "ceilings") ?? areaTheme?.Surfaces.Ceilings ?? defaultTileset?.CeilingSurface ?? wall;
        string door = Text(voxels, "doors") ?? areaTheme?.Surfaces.Doors ?? defaultTileset?.DoorSurface ?? wall;
        string doorMotion = Text(voxels, "door_motion") ?? defaultTileset?.DoorMotion ?? "swing";
        string surfaceMode = Text(voxels, "surface_mode") ?? "greedy_cubes";
        float vertexOcclusion = (float)Math.Clamp(Number(voxels, "vertex_occlusion", 0), 0, 1);
        List<VoxelDensityBrush> brushes = [];
        if (voxels.TryGetProperty("brushes", out JsonElement brushesJson) && brushesJson.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement brushJson in brushesJson.EnumerateArray())
            {
                brushes.Add(ReadBrush(brushJson));
            }
        }

        string? basicStyle = Text(voxels, "style")
            ?? areaTheme?.StyleForRole(areaRole)
            ?? (defaultTileset is { HasKitStyle: true } ? defaultTileset.StyleId : null);
        VoxelProfile basic = new(VoxelShape.Open, 0, ceiling, Facing.North, 0, VoxelCorner.NorthEast, wall, floor, ceilingSurface) { Style = basicStyle };

        Dictionary<char, VoxelProfile> profiles = [];
        if (definitions is not null && voxels.TryGetProperty("tilesets", out JsonElement tilesetsMap))
        {
            foreach (JsonProperty entry in tilesetsMap.EnumerateObject())
            {
                if (entry.Name.Length == 1 && definitions.TryReferenceValue(area, $"$.voxels.tilesets.{entry.Name}") is Definition glyphTsDef)
                {
                    VoxelTileset glyphTs = VoxelTileset.Read(definitions, glyphTsDef);
                    int glyphCeil = glyphTs.HasExplicitHeight
                        ? Math.Max(1, (int)Math.Round(glyphTs.Height * authoredResolution / cellSize)) * detail
                        : basic.Ceiling;
                    profiles[entry.Name[0]] = new VoxelProfile(
                        VoxelShape.Open,
                        basic.Floor,
                        glyphCeil,
                        Facing.North,
                        0,
                        VoxelCorner.NorthEast,
                        glyphTs.WallSurface ?? basic.WallSurface,
                        glyphTs.FloorSurface ?? basic.FloorSurface,
                        glyphTs.CeilingSurface ?? basic.CeilingSurface)
                    {
                        Style = glyphTs.HasKitStyle ? glyphTs.StyleId : basic.Style,
                        DoorSurface = glyphTs.DoorSurface,
                        DoorJambSurface = glyphTs.JambSurface,
                        DoorMotion = glyphTs.HasExplicitDoorMotion ? glyphTs.DoorMotion : null,
                    };
                }
            }
        }

        bool hasPerProfileSky = false;
        if (voxels.TryGetProperty("profiles", out JsonElement authored))
        {
            foreach (JsonProperty profile in authored.EnumerateObject())
            {
                VoxelTileset? profileTileset = definitions is not null
                    && profile.Value.TryGetProperty("tileset", out _)
                    && definitions.TryReferenceValue(area, $"$.voxels.profiles.{profile.Name}.tileset") is Definition profTsDef
                        ? VoxelTileset.Read(definitions, profTsDef)
                        : null;
                VoxelProfile parsedProfile = Profile(profile.Value, basic, detail, authoredResolution, cellSize, kit, areaTheme, areaRole, profileTileset);
                hasPerProfileSky |= parsedProfile.Sky;
                profiles[profile.Name[0]] = parsedProfile;
            }
        }

        VoxelProfile[,] cells = new VoxelProfile[width, height];
        List<string> rows = voxels.TryGetProperty("cells", out JsonElement rowsJson)
            ? rowsJson.EnumerateArray().Select(row => row.GetString()!).ToList()
            : [];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                char key = y < rows.Count && x < rows[y].Length ? rows[y][x] : Default[0];
                cells[x, y] = profiles.TryGetValue(key, out VoxelProfile? profile) ? profile : basic;
            }
        }

        int defaultThickness = defaultTileset?.WallThickness ?? 1;
        int defaultDoorHeight = defaultTileset is not null
            ? defaultTileset.DoorHeightVoxelsFor(authoredResolution, cellSize, authoredCeiling)
            : Math.Max(1, authoredCeiling * 3 / 4);
        string? kitText = Text(voxels, "kit");
        bool hasKit = kitText is not null
            || (voxels.TryGetProperty("kits", out JsonElement kitsArr) && kitsArr.ValueKind == JsonValueKind.Array && kitsArr.GetArrayLength() > 0)
            || kit is not null;

        (List<VoxelProp> props, List<VoxelPlacedObject> objects, List<VoxelPlacedMesh> meshes) = ReadPropsObjectsAndMeshes(area, voxels, definitions);

        return new AreaVoxels(
            surfacesId,
            resolution,
            detail,
            cellSize,
            Number(voxels, "eye_height", cellSize * 0.5),
            Integer(voxels, "wall_thickness", defaultThickness) * detail,
            Integer(voxels, "door_height", defaultDoorHeight) * detail,
            door,
            doorMotion,
            surfaceMode,
            vertexOcclusion,
            brushes,
            voxels.TryGetProperty("breakable", out JsonElement breakable) && breakable.GetBoolean(),
            props,
            cells)
        {
            InsideSurface = Text(voxels, "inside") ?? defaultTileset?.InsideSurface,
            DefaultJambSurface = defaultTileset?.JambSurface,
            Kit = kitText,
            HasKit = hasKit,
            Pieces = ReadPieces(voxels),
            Objects = objects,
            Meshes = meshes,
            AreaHasSky = area.Json.TryGetProperty("sky", out _),
            HasPerProfileSky = hasPerProfileSky,
        };
    }

    /// <summary>The names of the shapes, slope sides and diagonal corners, as data writes them.</summary>
    public static IReadOnlyList<string> ShapeNames { get; } = ["open", "solid", "slope", "diagonal"];

    public static IReadOnlyList<string> CornerNames { get; } = ["north_east", "north_west", "south_east", "south_west"];

    public static IReadOnlyList<string> SurfaceModeNames { get; } = ["greedy_cubes", "dual_contouring", "marching_cubes"];

    public static IReadOnlyList<string> VertexPlacementNames { get; } = ["sharp", "smooth", "blocky"];

    public static IReadOnlyList<string> DensityBrushShapes { get; } = ["sphere", "box"];

    public static IReadOnlyList<string> DensityBrushOperations { get; } = ["add", "subtract", "smooth", "paint"];

    /// <summary>
    /// Canonical <c>BrokenProps</c> identity key for a <c>shapes</c>-backed voxel prop, shared by validation,
    /// <see cref="Domains.VoxelDomain"/> break dispatch, and the voxel renderer so floor/ceiling and explicit-ID props never collide.
    /// </summary>
    public static string PropBreakKey(string areaQualifiedId, string? explicitId, int cellX, int cellY, bool hangs)
    {
        if (!string.IsNullOrWhiteSpace(explicitId))
        {
            return $"{areaQualifiedId}@{explicitId.Trim()}";
        }

        string cellKey = $"{areaQualifiedId}@{cellX},{cellY}";
        return hangs ? $"{cellKey}#ceiling" : cellKey;
    }

    private static (List<VoxelProp> Props, List<VoxelPlacedObject> Objects, List<VoxelPlacedMesh> Meshes) ReadPropsObjectsAndMeshes(
        Definition area,
        JsonElement voxels,
        IDefinitionLookup? definitions)
    {
        List<VoxelProp> props = [];
        List<VoxelPlacedObject> objects = ReadObjects(area, voxels, definitions);
        List<VoxelPlacedMesh> meshes = ReadMeshes(area, voxels, definitions);

        if (!voxels.TryGetProperty("props", out JsonElement placed) || placed.ValueKind != JsonValueKind.Array)
        {
            return (props, objects, meshes);
        }

        Dictionary<string, PropSetEntry>? areaPropCatalog = null;
        if (definitions is not null && voxels.TryGetProperty("prop_sets", out JsonElement propSetsEl) && propSetsEl.ValueKind == JsonValueKind.Array)
        {
            List<Definition> sets = [];
            for (int i = 0; i < propSetsEl.GetArrayLength(); i++)
            {
                if (definitions.TryReferenceValue(area, $"$.voxels.prop_sets[{i}]") is Definition setDef)
                {
                    sets.Add(setDef);
                }
            }

            if (sets.Count > 0)
            {
                areaPropCatalog = PropSet.Compose(definitions, sets);
            }
        }

        bool hasInlineShapes = voxels.TryGetProperty("prop_shapes", out JsonElement shapes);
        bool shine = voxels.TryGetProperty("prop_lights", out JsonElement lights);
        Dictionary<string, List<VoxelPropBox>> readShapes = new(StringComparer.Ordinal);
        int propIndex = 0;
        foreach (JsonElement prop in placed.EnumerateArray())
        {
            JsonElement at = prop.GetProperty("at");
            int cellX = at[0].GetInt32();
            int cellY = at[1].GetInt32();
            string? explicitAnchor = Text(prop, "anchor");
            bool hasExplicitOnBreak = prop.TryGetProperty("on_break", out _);
            string? explicitOnBreakId = hasExplicitOnBreak
                ? definitions?.TryReferenceValue(area, $"$.voxels.props[{propIndex}].on_break")?.QualifiedId ?? Text(prop, "on_break")
                : null;

            if (prop.TryGetProperty("shape", out JsonElement shapeEl) && shapeEl.ValueKind == JsonValueKind.String)
            {
                string name = shapeEl.GetString()!;
                if (hasInlineShapes && shapes.TryGetProperty(name, out JsonElement shapeBoxes))
                {
                    if (!readShapes.TryGetValue(name, out List<VoxelPropBox>? boxes))
                    {
                        boxes = PropSet.ReadBoxes(shapeBoxes);
                        readShapes[name] = boxes;
                    }

                    VoxelPropLight? shines = null;
                    if (shine && lights.TryGetProperty(name, out JsonElement light))
                    {
                        JsonElement from = light.GetProperty("at");
                        shines = new VoxelPropLight(from[0].GetDouble(), from[1].GetDouble(), from[2].GetDouble(), VoxelKit.ReadLight(light, $"$.voxels.prop_lights.{name}"));
                    }

                    bool breakable = !prop.TryGetProperty("breakable", out JsonElement brkEl) || brkEl.GetBoolean();
                    int turn = prop.TryGetProperty("turn", out JsonElement turnEl)
                        ? turnEl.GetInt32() & 3
                        : prop.TryGetProperty("yaw", out JsonElement yawEl)
                            ? ((int)Math.Round(yawEl.GetDouble() / 90.0)) & 3
                            : 0;
                    string? shapeExplicitId = Text(prop, "id") is string sid && !string.IsNullOrWhiteSpace(sid) ? sid.Trim() : null;
                    props.Add(new VoxelProp(
                        name,
                        cellX,
                        cellY,
                        turn,
                        boxes,
                        hasExplicitOnBreak,
                        explicitAnchor == "ceiling",
                        shines,
                        propIndex,
                        breakable,
                        explicitOnBreakId,
                        shapeExplicitId));
                }
            }
            else if (prop.TryGetProperty("prop", out JsonElement propNameEl) && propNameEl.ValueKind == JsonValueKind.String)
            {
                string propId = propNameEl.GetString()!;
                PropSetEntry? entry = null;
                if (definitions is not null && prop.TryGetProperty("set", out _) && definitions.TryReferenceValue(area, $"$.voxels.props[{propIndex}].set") is Definition explicitSet)
                {
                    PropSet.Read(definitions, explicitSet).Props.TryGetValue(propId, out entry);
                }
                else if (areaPropCatalog is not null)
                {
                    areaPropCatalog.TryGetValue(propId, out entry);
                }

                if (entry is not null)
                {
                    bool hangs = (explicitAnchor ?? (entry.Anchor == "ceiling" ? "ceiling" : "floor")) == "ceiling";
                    bool hasYaw = prop.TryGetProperty("yaw", out JsonElement yawEl);
                    bool hasTurn = prop.TryGetProperty("turn", out JsonElement turnEl);
                    int turn = hasTurn ? turnEl.GetInt32() & 3 : hasYaw ? ((int)Math.Round(yawEl.GetDouble() / 90.0)) & 3 : 0;
                    double yaw = hasYaw ? yawEl.GetDouble() : turn * 90.0;
                    string? onBreakEventId = explicitOnBreakId ?? entry.OnBreakEventId;
                    bool tellsBreak = onBreakEventId is not null;
                    string? explicitIdTrimmed = Text(prop, "id") is string idText && !string.IsNullOrWhiteSpace(idText)
                        ? idText.Trim()
                        : null;
                    string explicitId = explicitIdTrimmed ?? $"{entry.Id}@{propIndex}";

                    switch (entry.Backing)
                    {
                        case PropBackingKind.Shapes:
                            bool shapeBreakable = prop.TryGetProperty("breakable", out JsonElement sbEl) ? sbEl.GetBoolean() : entry.Breakable;
                            props.Add(new VoxelProp(
                                entry.Id,
                                cellX,
                                cellY,
                                turn,
                                entry.Boxes ?? [],
                                tellsBreak,
                                hangs,
                                entry.Light,
                                propIndex,
                                shapeBreakable,
                                onBreakEventId,
                                explicitIdTrimmed));
                            break;

                        case PropBackingKind.CubeObject:
                            (double X, double Y, double Z) objOffset = entry.Offset;
                            if (prop.TryGetProperty("offset", out JsonElement objOffEl) && objOffEl.ValueKind == JsonValueKind.Array && objOffEl.GetArrayLength() == 3)
                            {
                                objOffset = (objOffEl[0].GetDouble(), objOffEl[1].GetDouble(), objOffEl[2].GetDouble());
                            }

                            double objScale = prop.TryGetProperty("scale", out JsonElement objScaleEl) ? objScaleEl.GetDouble() : entry.Scale;
                            bool objLoose = prop.TryGetProperty("loose", out JsonElement objLooseEl) ? objLooseEl.GetBoolean() : entry.Loose;
                            bool objBreakable = prop.TryGetProperty("breakable", out JsonElement objBreakEl) ? objBreakEl.GetBoolean() : entry.Breakable;
                            Dictionary<string, string>? mergedMats = null;
                            if (entry.Materials is not null || (prop.TryGetProperty("materials", out JsonElement propMatsEl) && propMatsEl.ValueKind == JsonValueKind.Object))
                            {
                                mergedMats = entry.Materials is not null
                                    ? new Dictionary<string, string>(entry.Materials, StringComparer.Ordinal)
                                    : new Dictionary<string, string>(StringComparer.Ordinal);
                                if (prop.TryGetProperty("materials", out JsonElement overrideMats) && overrideMats.ValueKind == JsonValueKind.Object)
                                {
                                    foreach (JsonProperty mat in overrideMats.EnumerateObject())
                                    {
                                        mergedMats[mat.Name] = mat.Value.GetString()!;
                                    }
                                }
                            }

                            objects.Add(new VoxelPlacedObject(
                                explicitId,
                                entry.ObjectAssetId!,
                                propIndex,
                                cellX,
                                cellY,
                                null,
                                objOffset,
                                yaw,
                                objScale,
                                objLoose,
                                objBreakable,
                                mergedMats,
                                tellsBreak,
                                SourceList: "props",
                                OnBreakEventId: onBreakEventId));
                            break;

                        case PropBackingKind.Mesh:
                            (double X, double Y, double Z) meshOffset = entry.Offset;
                            if (prop.TryGetProperty("offset", out JsonElement meshOffEl) && meshOffEl.ValueKind == JsonValueKind.Array && meshOffEl.GetArrayLength() == 3)
                            {
                                meshOffset = (meshOffEl[0].GetDouble(), meshOffEl[1].GetDouble(), meshOffEl[2].GetDouble());
                            }

                            double meshScale = prop.TryGetProperty("scale", out JsonElement meshScaleEl) ? meshScaleEl.GetDouble() : entry.Scale;
                            bool meshSolid = prop.TryGetProperty("solid", out JsonElement meshSolidEl) ? meshSolidEl.GetBoolean() : entry.Solid;
                            (double W, double D, double H) meshCollider = entry.Collider is { W: > 0, D: > 0, H: > 0 } ? entry.Collider : PropSet.DefaultMeshCollider;
                            if (prop.TryGetProperty("collider", out JsonElement meshColEl) && meshColEl.ValueKind == JsonValueKind.Array && meshColEl.GetArrayLength() == 3)
                            {
                                meshCollider = (meshColEl[0].GetDouble(), meshColEl[1].GetDouble(), meshColEl[2].GetDouble());
                            }

                            meshes.Add(new VoxelPlacedMesh(
                                explicitId,
                                entry.MeshAssetId!,
                                propIndex,
                                cellX,
                                cellY,
                                null,
                                meshOffset,
                                yaw,
                                meshScale,
                                hangs,
                                meshSolid,
                                meshCollider));
                            break;
                    }
                }
            }

            propIndex++;
        }

        return (props, objects, meshes);
    }

    private static List<VoxelPlacedMesh> ReadMeshes(Definition area, JsonElement voxels, IDefinitionLookup? definitions)
    {
        List<VoxelPlacedMesh> meshes = [];
        if (!voxels.TryGetProperty("meshes", out JsonElement placed) || placed.ValueKind != JsonValueKind.Array)
        {
            return meshes;
        }

        int index = 0;
        foreach (JsonElement entry in placed.EnumerateArray())
        {
            string rawAsset = entry.GetProperty("mesh").GetString()!;
            string assetId = definitions?.TryReferenceValue(area, $"$.voxels.meshes[{index}].mesh") is Definition resolved
                ? resolved.QualifiedId
                : rawAsset;
            string id = Text(entry, "id") is string explicitId && !string.IsNullOrWhiteSpace(explicitId)
                ? explicitId
                : $"{assetId}@{index}";
            int? cellX = null;
            int? cellY = null;
            if (entry.TryGetProperty("at", out JsonElement atEl) && atEl.ValueKind == JsonValueKind.Array && atEl.GetArrayLength() == 2)
            {
                cellX = atEl[0].GetInt32();
                cellY = atEl[1].GetInt32();
            }

            (double X, double Y, double Z)? pos = null;
            if (entry.TryGetProperty("pos", out JsonElement posEl) && posEl.ValueKind == JsonValueKind.Array && posEl.GetArrayLength() == 3)
            {
                pos = (posEl[0].GetDouble(), posEl[1].GetDouble(), posEl[2].GetDouble());
            }

            (double X, double Y, double Z) offset = default;
            if (entry.TryGetProperty("offset", out JsonElement offEl) && offEl.ValueKind == JsonValueKind.Array && offEl.GetArrayLength() == 3)
            {
                offset = (offEl[0].GetDouble(), offEl[1].GetDouble(), offEl[2].GetDouble());
            }

            double yaw = Number(entry, "yaw", 0);
            double scale = Number(entry, "scale", 1);
            bool hangs = Text(entry, "anchor") == "ceiling";
            bool solid = !entry.TryGetProperty("solid", out JsonElement solidEl) || solidEl.GetBoolean();
            (double W, double D, double H) collider = PropSet.DefaultMeshCollider;
            if (entry.TryGetProperty("collider", out JsonElement colEl) && colEl.ValueKind == JsonValueKind.Array && colEl.GetArrayLength() == 3)
            {
                collider = (colEl[0].GetDouble(), colEl[1].GetDouble(), colEl[2].GetDouble());
            }

            meshes.Add(new VoxelPlacedMesh(id, assetId, index, cellX, cellY, pos, offset, yaw, scale, hangs, solid, collider));
            index++;
        }

        return meshes;
    }

    private static List<VoxelPlacedPiece> ReadPieces(JsonElement voxels)
    {
        List<VoxelPlacedPiece> pieces = [];
        if (voxels.TryGetProperty("pieces", out JsonElement placed))
        {
            foreach (JsonElement piece in placed.EnumerateArray())
            {
                JsonElement at = piece.GetProperty("at");
                Facings.TryParse(Text(piece, "wall")!, out Facing side);
                pieces.Add(new VoxelPlacedPiece(Text(piece, "id")!, Text(piece, "piece")!, at[0].GetInt32(), at[1].GetInt32(), side, Integer(piece, "height", 0), piece.TryGetProperty("on_break", out _)));
            }
        }

        return pieces;
    }

    private static List<VoxelPlacedObject> ReadObjects(Definition area, JsonElement voxels, IDefinitionLookup? definitions)
    {
        List<VoxelPlacedObject> objects = [];
        if (!voxels.TryGetProperty("objects", out JsonElement placed) || placed.ValueKind != JsonValueKind.Array)
        {
            return objects;
        }

        int index = 0;
        foreach (JsonElement entry in placed.EnumerateArray())
        {
            string rawAsset = entry.GetProperty("object").GetString()!;
            string assetId = definitions?.TryReferenceValue(area, $"$.voxels.objects[{index}].object") is Definition resolved
                ? resolved.QualifiedId
                : rawAsset;
            string id = Text(entry, "id") is string explicitId && !string.IsNullOrWhiteSpace(explicitId)
                ? explicitId
                : $"{assetId}@{index}";
            int? cellX = null;
            int? cellY = null;
            if (entry.TryGetProperty("at", out JsonElement atEl) && atEl.ValueKind == JsonValueKind.Array && atEl.GetArrayLength() == 2)
            {
                cellX = atEl[0].GetInt32();
                cellY = atEl[1].GetInt32();
            }

            (double X, double Y, double Z)? pos = null;
            if (entry.TryGetProperty("pos", out JsonElement posEl) && posEl.ValueKind == JsonValueKind.Array && posEl.GetArrayLength() == 3)
            {
                pos = (posEl[0].GetDouble(), posEl[1].GetDouble(), posEl[2].GetDouble());
            }

            (double X, double Y, double Z) offset = default;
            if (entry.TryGetProperty("offset", out JsonElement offEl) && offEl.ValueKind == JsonValueKind.Array && offEl.GetArrayLength() == 3)
            {
                offset = (offEl[0].GetDouble(), offEl[1].GetDouble(), offEl[2].GetDouble());
            }

            double yaw = Number(entry, "yaw", 0);
            double scale = Number(entry, "scale", 1);
            bool loose = entry.TryGetProperty("loose", out JsonElement looseEl) && looseEl.GetBoolean();
            bool breakable = !entry.TryGetProperty("breakable", out JsonElement breakableEl) || breakableEl.GetBoolean();
            Dictionary<string, string>? materials = null;
            if (entry.TryGetProperty("materials", out JsonElement matsEl) && matsEl.ValueKind == JsonValueKind.Object)
            {
                materials = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (JsonProperty mat in matsEl.EnumerateObject())
                {
                    materials[mat.Name] = mat.Value.GetString()!;
                }
            }

            objects.Add(new VoxelPlacedObject(
                id,
                assetId,
                index,
                cellX,
                cellY,
                pos,
                offset,
                yaw,
                scale,
                loose,
                breakable,
                materials,
                entry.TryGetProperty("on_break", out _)));
            index++;
        }

        return objects;
    }

    private static VoxelDensityBrush ReadBrush(JsonElement json)
    {
        string shape = json.GetProperty("shape").GetString()!;
        string op = json.GetProperty("op").GetString()!;
        string? surface = Text(json, "surface");
        double strength = Math.Clamp(Number(json, "strength", 1.0), 0.001, 1.0);
        if (string.Equals(shape, "box", StringComparison.Ordinal))
        {
            JsonElement minEl = json.GetProperty("min");
            JsonElement maxEl = json.GetProperty("max");
            return new VoxelDensityBrush(
                "box",
                op,
                0,
                0,
                0,
                0,
                minEl[0].GetDouble(),
                minEl[1].GetDouble(),
                minEl[2].GetDouble(),
                maxEl[0].GetDouble(),
                maxEl[1].GetDouble(),
                maxEl[2].GetDouble(),
                surface,
                strength);
        }

        JsonElement centerEl = json.GetProperty("center");
        return new VoxelDensityBrush(
            "sphere",
            op,
            centerEl[0].GetDouble(),
            centerEl[1].GetDouble(),
            centerEl[2].GetDouble(),
            json.GetProperty("radius").GetDouble(),
            0,
            0,
            0,
            0,
            0,
            0,
            surface,
            strength);
    }

    private static VoxelProfile Profile(
        JsonElement json,
        VoxelProfile basic,
        int detail,
        int authoredResolution,
        double cellSize,
        VoxelKit? kit,
        VoxelTheme? areaTheme,
        string? areaRole,
        VoxelTileset? profileTileset)
    {
        VoxelShape shape = json.TryGetProperty("shape", out JsonElement shapeJson)
            ? (VoxelShape)ShapeNames.ToList().IndexOf(shapeJson.GetString()!)
            : VoxelShape.Open;
        Facing rises = Facing.North;
        if (json.TryGetProperty("rises", out JsonElement risesJson))
        {
            Facings.TryParse(risesJson.GetString()!, out rises);
        }

        VoxelCorner open = json.TryGetProperty("open", out JsonElement openJson)
            ? (VoxelCorner)CornerNames.ToList().IndexOf(openJson.GetString()!)
            : VoxelCorner.NorthEast;

        string? profileThemeName = Text(json, "theme");
        string? profileRole = Text(json, "role");
        VoxelTheme? profileTheme = profileThemeName is not null && kit is not null
            ? kit.Themes.GetValueOrDefault(profileThemeName)
            : (profileRole is not null ? areaTheme : null);

        string? style = Text(json, "style");
        if (style is null)
        {
            if (profileTheme is not null)
            {
                // Switching to a new theme without an explicit role uses that theme's default hall/pillar role (matching VoxelKitDomain validation).
                string? effectiveRole = profileRole ?? (profileThemeName is not null || shape == VoxelShape.Solid ? null : areaRole);
                style = profileTheme.StyleForRole(effectiveRole, shape == VoxelShape.Solid);
            }
            else if (profileTileset is { HasKitStyle: true })
            {
                style = profileTileset.StyleId;
            }
            else if (shape != VoxelShape.Solid)
            {
                style = basic.Style;
            }
        }

        int ceiling = json.TryGetProperty("ceiling", out JsonElement ceilingEl)
            ? ceilingEl.GetInt32() * detail
            : profileTileset is { HasExplicitHeight: true }
                ? Math.Max(1, (int)Math.Round(profileTileset.Height * authoredResolution / cellSize)) * detail
                : basic.Ceiling;

        return new VoxelProfile(
            shape,
            json.TryGetProperty("floor", out JsonElement floor) ? floor.GetInt32() * detail : basic.Floor,
            ceiling,
            rises,
            Integer(json, "rise", 0) * detail,
            open,
            Text(json, "walls") ?? profileTheme?.Surfaces.Walls ?? profileTileset?.WallSurface ?? basic.WallSurface,
            Text(json, "floors") ?? profileTheme?.Surfaces.Floors ?? profileTileset?.FloorSurface ?? basic.FloorSurface,
            Text(json, "ceilings") ?? profileTheme?.Surfaces.Ceilings ?? profileTileset?.CeilingSurface ?? basic.CeilingSurface)
        {
            // Rock wears the rooms' style unless it names its own (or its own theme/tileset).
            Style = style,
            DoorSurface = profileTheme?.Surfaces.Doors ?? profileTileset?.DoorSurface,
            DoorJambSurface = profileTileset?.JambSurface,
            DoorMotion = profileTileset is { HasExplicitDoorMotion: true } ? profileTileset.DoorMotion : null,
            Sky = json.TryGetProperty("sky", out JsonElement skyEl) && skyEl.GetBoolean(),
        };
    }

    private static int Integer(JsonElement json, string field, int fallback) =>
        json.TryGetProperty(field, out JsonElement value) ? value.GetInt32() : fallback;

    private static double Number(JsonElement json, string field, double fallback) =>
        json.TryGetProperty(field, out JsonElement value) ? value.GetDouble() : fallback;

    private static string? Text(JsonElement json, string field) =>
        json.TryGetProperty(field, out JsonElement value) ? value.GetString() : null;
}
