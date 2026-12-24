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

/// <summary>
/// The smoke and water of the area being played, from the host that runs them through its rooms. It only answers;
/// who sees whom and how fast anyone wades is decided by whoever asks. A game without such a host has clear air and
/// dry floors.
/// </summary>
public interface IAreaFlows
{
    /// <summary>The area it runs in, by qualified ID.</summary>
    string Area { get; }

    AirAt Air(WorldPoint at);

    WaterAt Water(WorldPoint at);

    /// <summary>The share of light, 0 to 1, that smoke lets through from one point to another. Walls are not looked at.</summary>
    double SeenThrough(WorldPoint from, WorldPoint to);
}
