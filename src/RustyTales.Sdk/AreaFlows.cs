namespace RustyTales.Sdk;

/// <summary>The air at a point.</summary>
/// <param name="Smoke">Grams of smoke in a cubic metre. In a tenth of a gram a wall is seen 3 m off, in a gram nothing is.</param>
/// <param name="Warmth">Kelvin over the air outside.</param>
public readonly record struct AirAt(double Smoke, double Warmth);

/// <summary>The water at a point.</summary>
/// <param name="Depth">How deep the point is under the surface, in the world's units; 0 where it is dry.</param>
/// <param name="FlowX">The current's speed east, a second.</param>
/// <param name="FlowY">The current's speed south, a second.</param>
/// <param name="FlowZ">The current's speed up, a second.</param>
public readonly record struct WaterAt(double Depth, double FlowX, double FlowY, double FlowZ);

/// <summary>The fire at a point.</summary>
/// <param name="Burning">Whether something burns right there.</param>
/// <param name="Heat">Kilowatts a square metre it gives whoever stands there: 1 is a hot sun, 2.5 hurts, 20 is in the flames.</param>
public readonly record struct FireAt(bool Burning, double Heat);

/// <summary>One active hearth of burning voxels, in world units (east, south, up) and kilowatts.</summary>
public readonly record struct FlowHearth(double X, double Y, double Z, double Kilowatts);

/// <summary>Area-wide summary of active fire, smoke and water in the area's rooms.</summary>
public readonly record struct FlowSummary(
    int BurningVoxels,
    double BurningKilowatts,
    double SmokeGrams,
    double WaterCubicMetres,
    int WaterMovingCells,
    IReadOnlyList<FlowHearth> Hearths)
{
    public static FlowSummary Empty { get; } = new(0, 0, 0, 0, 0, []);
}

/// <summary>
/// The smoke, water and fire of the area being played, from the host that runs them through its rooms. It only answers;
/// who sees whom, how fast anyone wades and whom the fire hurts is decided by whoever asks. A game without such a host
/// has clear air and dry floors, and nothing in it burns.
/// </summary>
public interface IAreaFlows
{
    /// <summary>The area it runs in, by qualified ID.</summary>
    string Area { get; }

    /// <summary>Whether it has not looked at all of its rooms yet, as for a moment after a load. Until it has, all of them are clear and dry.</summary>
    bool Pending { get; }

    AirAt Air(WorldPoint at);

    WaterAt Water(WorldPoint at);

    FireAt Fire(WorldPoint at);

    /// <summary>Area-wide summary of active burning voxels, fire power, smoke load, standing water and active hearths.</summary>
    FlowSummary Summary() => FlowSummary.Empty;

    /// <summary>
    /// How far a current from <paramref name="from"/> runs to each of <paramref name="feet"/>, through water and what
    /// conducts, or null for those it does not reach within <paramref name="reach"/>. The host shows it as well.
    /// </summary>
    IReadOnlyList<double?> Shock(WorldPoint from, double reach, IReadOnlyList<WorldPoint> feet);

    /// <summary>The share of light, 0 to 1, that smoke lets through from one point to another. Walls are not looked at.</summary>
    double SeenThrough(WorldPoint from, WorldPoint to);
}
