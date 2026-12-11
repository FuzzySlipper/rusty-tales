namespace RustyTales.Sdk;

/// <summary>
/// What a domain adds to what the party sees around it. <see cref="Look"/> gives one line for
/// <c>look</c>, or null when it has nothing to show, naming only what stands on cells
/// <c>visible</c> says the party can see. <see cref="Inspect"/> names what stands on one cell
/// for <c>inspect</c>, which asks only about cells the party can see. Both read state; they
/// never change it or roll.
/// </summary>
public sealed record Sight(
    string Id,
    Func<DomainContext, Func<int, int, bool>, string?> Look,
    Func<DomainContext, int, int, IReadOnlyList<string>> Inspect);
