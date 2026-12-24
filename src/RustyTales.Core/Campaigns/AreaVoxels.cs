using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using RustyTales.Core.Definitions;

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
        double cellSize,
        double eyeHeight,
        int wallThickness,
        int doorHeight,
        string doorSurface,
        string doorMotion,
        string surfaceMode,
        float vertexOcclusion,
        IReadOnlyList<VoxelDensityBrush> brushes,
        VoxelProfile[,] cells)
    {
        Surfaces = surfaces;
        Resolution = resolution;
        CellSize = cellSize;
        EyeHeight = eyeHeight;
        WallThickness = wallThickness;
        DoorHeight = doorHeight;
        DoorSurface = doorSurface;
        DoorMotion = doorMotion;
        SurfaceMode = surfaceMode;
        VertexOcclusion = vertexOcclusion;
        Brushes = brushes;
        _cells = cells;
    }

    /// <summary>The surface set's qualified ID.</summary>
    public string Surfaces { get; }

    /// <summary>Voxels across one cell.</summary>
    public int Resolution { get; }

    /// <summary>Metres across one cell.</summary>
    public double CellSize { get; }

    /// <summary>The first-person eye above the floor, in metres.</summary>
    public double EyeHeight { get; }

    /// <summary>Voxels an edge wall reaches into each cell it bounds.</summary>
    public int WallThickness { get; }

    /// <summary>Voxels a closed door stands above the floor; wall fills above it.</summary>
    public int DoorHeight { get; }

    public string DoorSurface { get; }

    /// <summary>How voxel map doors animate when opened: <c>"swing"</c> (hinged 90 deg, default), <c>"slide"</c> (recess into jamb), or <c>"none"</c>.</summary>
    public string DoorMotion { get; }

    /// <summary>Default surface reconstruction mode for the area: <c>"greedy_cubes"</c> (default), <c>"dual_contouring"</c>, or <c>"marching_cubes"</c>.</summary>
    public string SurfaceMode { get; }

    /// <summary>Vertex ambient occlusion strength for reconstructed surfaces (0..1; 0 disables it).</summary>
    public float VertexOcclusion { get; }

    /// <summary>Static signed-density sculpting brushes applied after building the area's discrete voxels.</summary>
    public IReadOnlyList<VoxelDensityBrush> Brushes { get; }

    public int Width => _cells.GetLength(0);

    public int Height => _cells.GetLength(1);

    public VoxelProfile At(int x, int y) => _cells[x, y];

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

    /// <summary>Reads <paramref name="area"/>'s checked <c>voxels</c> block over a <paramref name="width"/> by <paramref name="height"/> map.</summary>
    public static AreaVoxels Read(Definition area, string surfacesId, int width, int height)
    {
        // An area is asked for by one or two surface sets and its one size, so its readings stay with its definition.
        ConcurrentDictionary<(string, int, int), AreaVoxels> read = Readings.GetValue(area, static _ => new());
        return read.GetOrAdd((surfacesId, width, height), static (key, from) => Parse(from, key.Item1, key.Item2, key.Item3), area);
    }

    private static readonly ConditionalWeakTable<Definition, ConcurrentDictionary<(string, int, int), AreaVoxels>> Readings = [];

    private static AreaVoxels Parse(Definition area, string surfacesId, int width, int height)
    {
        JsonElement voxels = area.Json.GetProperty("voxels");
        int resolution = Integer(voxels, "resolution", 8);
        double cellSize = Number(voxels, "cell_size", 3);
        int ceiling = Integer(voxels, "ceiling", resolution);
        string wall = voxels.GetProperty("walls").GetString()!;
        string floor = voxels.GetProperty("floors").GetString()!;
        string ceilingSurface = Text(voxels, "ceilings") ?? wall;
        string door = Text(voxels, "doors") ?? wall;
        string doorMotion = Text(voxels, "door_motion") ?? "swing";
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

        VoxelProfile basic = new(VoxelShape.Open, 0, ceiling, Facing.North, 0, VoxelCorner.NorthEast, wall, floor, ceilingSurface);

        Dictionary<char, VoxelProfile> profiles = [];
        if (voxels.TryGetProperty("profiles", out JsonElement authored))
        {
            foreach (JsonProperty profile in authored.EnumerateObject())
            {
                profiles[profile.Name[0]] = Profile(profile.Value, basic);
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

        return new AreaVoxels(
            surfacesId,
            resolution,
            cellSize,
            Number(voxels, "eye_height", cellSize * 0.5),
            Integer(voxels, "wall_thickness", 1),
            Integer(voxels, "door_height", Math.Max(1, ceiling * 3 / 4)),
            door,
            doorMotion,
            surfaceMode,
            vertexOcclusion,
            brushes,
            cells);
    }

    /// <summary>The names of the shapes, slope sides and diagonal corners, as data writes them.</summary>
    public static IReadOnlyList<string> ShapeNames { get; } = ["open", "solid", "slope", "diagonal"];

    public static IReadOnlyList<string> CornerNames { get; } = ["north_east", "north_west", "south_east", "south_west"];

    public static IReadOnlyList<string> SurfaceModeNames { get; } = ["greedy_cubes", "dual_contouring", "marching_cubes"];

    public static IReadOnlyList<string> VertexPlacementNames { get; } = ["sharp", "smooth", "blocky"];

    public static IReadOnlyList<string> DensityBrushShapes { get; } = ["sphere", "box"];

    public static IReadOnlyList<string> DensityBrushOperations { get; } = ["add", "subtract", "smooth", "paint"];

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

    private static VoxelProfile Profile(JsonElement json, VoxelProfile basic)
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
        return new VoxelProfile(
            shape,
            Integer(json, "floor", basic.Floor),
            Integer(json, "ceiling", basic.Ceiling),
            rises,
            Integer(json, "rise", 0),
            open,
            Text(json, "walls") ?? basic.WallSurface,
            Text(json, "floors") ?? basic.FloorSurface,
            Text(json, "ceilings") ?? basic.CeilingSurface);
    }

    private static int Integer(JsonElement json, string field, int fallback) =>
        json.TryGetProperty(field, out JsonElement value) ? value.GetInt32() : fallback;

    private static double Number(JsonElement json, string field, double fallback) =>
        json.TryGetProperty(field, out JsonElement value) ? value.GetDouble() : fallback;

    private static string? Text(JsonElement json, string field) =>
        json.TryGetProperty(field, out JsonElement value) ? value.GetString() : null;
}
