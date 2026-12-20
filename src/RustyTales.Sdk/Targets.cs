namespace RustyTales.Sdk;

/// <summary>
/// Helpers for canonical opaque world target place keys (<c>&lt;prefix&gt;:&lt;body&gt;</c>),
/// owned by whichever domain registers that prefix via <see cref="DomainRegistration.TargetProvider"/>.
/// </summary>
public static class WorldPlace
{
    /// <summary>Extracts the prefix before the first <c>:</c>, or <see langword="null"/> if none.</summary>
    public static string? PrefixOf(string? place)
    {
        if (string.IsNullOrWhiteSpace(place))
        {
            return null;
        }

        string trimmed = place.Trim();
        int colon = trimmed.IndexOf(':', StringComparison.Ordinal);
        return colon > 0 && colon < trimmed.Length - 1 ? trimmed[..colon] : null;
    }
}

/// <summary>
/// Payload delivered to an SDK-registered target's <see cref="WorldTarget.OnStimulusDelivered"/>
/// callback when a systemic stimulus resolves against it.
/// </summary>
public sealed record WorldStimulusDelivery(
    DomainContext Context,
    string StimulusId,
    decimal RawAmount,
    decimal EffectiveAmount,
    string? SourcePlace,
    long NowMs);

/// <summary>
/// Generic resolved view of one addressable world target or entity holder, returned by an
/// owning domain's <see cref="IWorldTargetProvider"/>.
/// </summary>
public sealed class WorldTarget
{
    /// <summary>Canonical opaque place key (for example <c>party:0</c>, <c>worn:0:light:0</c>, <c>bodymember:area@goblin:m1</c>, <c>beacon:hill</c>).</summary>
    public required string Place { get; init; }

    /// <summary>Human-readable display name.</summary>
    public required string Name { get; init; }

    /// <summary>Logical target kind (for example <c>party</c>, <c>item</c>, <c>object</c>, <c>actor</c>, <c>tile</c>, <c>body</c>, <c>bodymember</c>, <c>beacon</c>).</summary>
    public required string Kind { get; init; }

    /// <summary>Optional display token emitted on <c>stimulus.delivered.target</c> (defaults to <see cref="LocalId"/> or <see cref="Name"/>).</summary>
    public string? DisplayToken { get; init; }

    /// <summary>Optional local ID for text-token matching and script queries.</summary>
    public string? LocalId { get; init; }

    /// <summary>Optional aliases for text-token matching.</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>Optional qualified definition ID.</summary>
    public string? DefinitionId { get; init; }

    /// <summary>Qualified area ID where this target physically sits, or <see langword="null"/> for non-area holders (such as town vault storage).</summary>
    public string? AreaId { get; init; }

    /// <summary>Exact spatial position in <see cref="AreaId"/> when spatial, or <see langword="null"/>.</summary>
    public WorldPoint? Position { get; init; }

    /// <summary>Optional 3D bounding half-extents (halfX, halfY, height) for continuous 3D targeting.</summary>
    public (double HalfX, double HalfY, double Height)? Extents { get; init; }

    /// <summary>Own tags carried by this target (used for material binding and interaction rule matching).</summary>
    public required IReadOnlySet<string> Tags { get; init; }

    /// <summary>Optional domain-owned payload carried between a Core provider and Core runtime services.</summary>
    public object? OwnerPayload { get; init; }

    /// <summary>Optional SDK-level callback invoked when a systemic stimulus is delivered to this target.</summary>
    public Action<WorldStimulusDelivery>? OnStimulusDelivered { get; init; }

    /// <summary>Optional SDK-level callback returning active condition qualified IDs on an SDK-only target.</summary>
    public Func<IReadOnlyList<string>>? ReadConditions { get; init; }

    /// <summary>Optional SDK-level callback to apply a condition qualified ID on an SDK-only target.</summary>
    public Func<string, bool>? ApplyCondition { get; init; }

    /// <summary>Optional SDK-level callback to remove a condition qualified ID on an SDK-only target.</summary>
    public Func<string, bool>? RemoveCondition { get; init; }
}

/// <summary>
/// Domain-registered target and entity-holder provider: owns one or more canonical place
/// prefixes, resolves opaque place handles, enumerates live spatial targets in an explicit area
/// (never defaulting to the active area), and reports containment / holder relations.
/// </summary>
public interface IWorldTargetProvider
{
    /// <summary>Unique provider ID (for example <c>party.targets</c>, <c>tactics.bodies</c>, <c>beacons.targets</c>).</summary>
    string Id { get; }

    /// <summary>Canonical opaque place prefixes owned exclusively by this provider (for example <c>["party"]</c>, <c>["body", "bodymember"]</c>).</summary>
    IReadOnlyList<string> Prefixes { get; }

    /// <summary>Resolves an exact canonical opaque place key owned by this provider, or <see langword="null"/> if absent.</summary>
    WorldTarget? Resolve(DomainContext context, string place);

    /// <summary>
    /// Enumerates live spatial targets currently present in <paramref name="areaId"/>.
    /// Must inspect only state already instantiated/persisted in <paramref name="areaId"/>,
    /// never default to the active area, and never include non-spatial or contained items.
    /// </summary>
    IEnumerable<WorldTarget> EnumerateSpatial(DomainContext context, string areaId);

    /// <summary>Returns canonical places contained directly inside <paramref name="place"/> (for example container items), or empty.</summary>
    IEnumerable<string> EnumerateChildren(DomainContext context, string place) => [];

    /// <summary>Returns the direct container place holding <paramref name="place"/>, or <see langword="null"/>.</summary>
    string? ParentOf(DomainContext context, string place) => null;

    /// <summary>Returns the creature or world object holding <paramref name="place"/> (for example worn/pack item -> party member), or <see langword="null"/>.</summary>
    string? HolderOf(DomainContext context, string place) => null;

    /// <summary>Enumerates all persisted/live places owned by this provider that may hold active timed conditions (for clock index rebuilds).</summary>
    IEnumerable<string> EnumerateAllPlaces(DomainContext context) => [];
}
