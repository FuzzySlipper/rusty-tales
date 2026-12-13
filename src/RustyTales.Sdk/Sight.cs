namespace RustyTales.Sdk;

/// <summary>
/// What a domain adds to what the party sees around it. <see cref="Look"/> gives one line for
/// <c>look</c>, or null when it has nothing to show, naming only what stands at points
/// <c>visible</c> says the party can see. <see cref="Inspect"/> names what stands at one world
/// point for <c>inspect</c>, which asks only about points the party can see. Both read state;
/// they never change it or roll.
/// </summary>
public sealed record Sight(
    string Id,
    Func<DomainContext, Func<WorldPoint, bool>, string?> Look,
    Func<DomainContext, WorldPoint, IReadOnlyList<string>> Inspect)
{
    /// <summary>Grid-cell adapter for domains whose occupants stand on integer (x, y) cells.</summary>
    public static Sight Grid(
        string id,
        Func<DomainContext, Func<int, int, bool>, string?> look,
        Func<DomainContext, int, int, IReadOnlyList<string>> inspect) =>
        new(
            id,
            (context, visible) => look(context, (x, y) => visible(new WorldPoint(string.Empty, x, y))),
            (context, point) => point.X == Math.Floor(point.X) && point.Y == Math.Floor(point.Y)
                ? inspect(context, (int)point.X, (int)point.Y)
                : []);
}
