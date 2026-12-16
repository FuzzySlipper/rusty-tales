using RustyTales.Kernel.Expressions;

namespace RustyTales.Kernel.Generation;

/// <summary>
/// What a generator rule reads: gen.&lt;field&gt; from the canvas and the run,
/// and in per-cell rules cell.&lt;field&gt; from the cell being looked at.
/// </summary>
public sealed class GenScope(
    GenCanvas canvas,
    IReadOnlyDictionary<string, decimal> parameters,
    int attempt,
    Func<int>? countDoors = null,
    Func<int>? countLockedDoors = null,
    Func<(int X, int Y), (int X, int Y), bool>? isLockedDoor = null)
{
    private readonly Dictionary<string, GenTerrain> _terrains = canvas.Terrains.ToDictionary(terrain => terrain.Name, StringComparer.Ordinal);

    /// <summary>The cell per-cell rules read; null for whole-canvas rules.</summary>
    public (int X, int Y)? Cell { get; set; }

    public Value Read(PathExpr path)
    {
        return path.Root == "gen" ? ReadGen(path) : ReadCell(path);
    }

    private Value ReadGen(PathExpr path)
    {
        return (path.Name, path.Key) switch
        {
            ("width", null) => Value.Of(canvas.Width),
            ("height", null) => Value.Of(canvas.Height),
            ("regions", null) => Value.Of(canvas.RegionCount()),
            ("doors", null) => Value.Of(countDoors?.Invoke() ?? DefaultDoorCount()),
            ("locked_doors", null) => Value.Of(countLockedDoors?.Invoke() ?? 0),
            ("one_way_doors", null) => Value.Of(DefaultOneWayDoorCount()),
            ("secret_doors", null) => Value.Of(DefaultSecretDoorCount()),
            ("attempt", null) => Value.Of(attempt + 1),
            ("param", string name) => parameters.TryGetValue(name, out decimal value)
                ? Value.Of(value)
                : throw new ExpressionException($"gen.param.{name} has no value: the generator declares no such parameter.", path.Column),
            ("count", string feature) => Value.Of(canvas.CountFeatures(feature)),
            ("spent", string layerId) => Value.Of(canvas.BudgetSpent(layerId)),
            ("cells", string terrain) => Value.Of(canvas.CountCells(Terrain(terrain, path))),
            _ => throw new ExpressionException($"gen.{path.Name} is not something a generator gives.", path.Column),
        };
    }

    private int DefaultDoorCount() =>
        canvas.MarkedEdges().Count(entry =>
            entry.Edge == GenEdge.Door
            && canvas.Passable(entry.A.X, entry.A.Y)
            && canvas.Passable(entry.B.X, entry.B.Y));

    private int DefaultOneWayDoorCount() =>
        canvas.MarkedEdges().Count(entry =>
            GenCanvas.IsOneWay(entry.Edge)
            && canvas.Passable(entry.A.X, entry.A.Y)
            && canvas.Passable(entry.B.X, entry.B.Y));

    private int DefaultSecretDoorCount() =>
        canvas.MarkedEdges().Count(entry =>
            entry.Edge == GenEdge.Secret
            && canvas.Passable(entry.A.X, entry.A.Y)
            && canvas.Passable(entry.B.X, entry.B.Y));

    private Value ReadCell(PathExpr path)
    {
        (int x, int y) = Cell ?? throw new ExpressionException($"cell.{path.Name} has no value here: this field is about the whole canvas, not one cell.", path.Column);
        return (path.Name, path.Key) switch
        {
            ("x", null) => Value.Of(x),
            ("y", null) => Value.Of(y),
            ("terrain", null) => Value.Of(canvas.TerrainAt(x, y).Name),
            ("feature", null) => Value.Of(canvas.FeatureAt(x, y)?.Kind ?? ""),
            ("region", null) => Value.Of(canvas.RegionAt(x, y)),
            ("region_size", null) => Value.Of(canvas.RegionSize(x, y)),
            ("locked", null) => Value.Of(canvas.IsLocked(x, y)),
            ("border", null) => Value.Of(Math.Min(Math.Min(x, y), Math.Min(canvas.Width - 1 - x, canvas.Height - 1 - y))),
            ("sightline", null) => Value.Of(canvas.Sightline(x, y)),
            ("is", string terrain) => Value.Of(canvas.TerrainAt(x, y) == Terrain(terrain, path)),
            ("near", string terrain) => Value.Of(canvas.Near(x, y, Terrain(terrain, path))),
            ("value", string channel) => Value.Of(Fixed.ToDecimal(canvas.ChannelAt(channel, x, y))),
            ("distance", string feature) => Value.Of(canvas.DistanceTo(feature, x, y)),
            ("distance_unlocked", string feature) => Value.Of(canvas.DistanceUnlocked(feature, x, y, isLockedDoor)),
            ("reachable", string feature) => Value.Of(canvas.DistanceUnlocked(feature, x, y, isLockedDoor) >= 0 ? 1 : 0),
            ("los", string feature) => Value.Of(canvas.HasLineOfSightTo(feature, x, y) ? 1 : 0),
            _ => throw new ExpressionException($"cell.{path.Name} is not something a canvas cell gives.", path.Column),
        };
    }

    private GenTerrain Terrain(string name, PathExpr path) =>
        _terrains.TryGetValue(name, out GenTerrain? terrain)
            ? terrain
            : throw new ExpressionException($"'{name}' is not a terrain of this generator.", path.Column);
}
