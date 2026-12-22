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
/// Full lossless snapshot of one active systemic condition on an SDK-only target, preserving
/// expiry kind/value, periodic emission schedule, and numeric condition values across lookups.
/// </summary>
public sealed record WorldTargetCondition(
    string ConditionId,
    string ExpiryKind = "permanent",
    long ExpiryLong = 0,
    decimal ExpiryDecimal = 0,
    long? NextEmitGameMs = null,
    IReadOnlyDictionary<string, decimal>? Values = null);

/// <summary>
/// Generic resolved view of one addressable world target or entity holder, returned by an
/// owning domain's <see cref="IWorldTargetProvider"/>.
/// </summary>
public sealed class WorldTarget
{
    /// <summary>Canonical opaque place key (for example <c>character:tale.ada</c>, <c>worn:tale.ada:light:0</c>, <c>bodymember:area@goblin:m1</c>, <c>beacon:hill</c>).</summary>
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

    /// <summary>
    /// Whether <see cref="Position"/> is the vertical center of <see cref="Extents"/> (<see langword="true"/>,
    /// as for doors and point interactables) rather than its base/feet (<see langword="false"/>, the default).
    /// </summary>
    public bool PositionIsCenter { get; init; }

    /// <summary>
    /// Optional surface-approach tolerance in world units for continuous 3D line-of-sight checks
    /// (for example a solid door slab or wall-mounted switch targeted at its own surface so its
    /// collider does not occlude itself, while walls or other doors in front still do).
    /// </summary>
    public double? SurfaceMargin { get; init; }

    /// <summary>Own tags carried by this target (used for material binding and interaction rule matching).</summary>
    public required IReadOnlySet<string> Tags { get; init; }

    /// <summary>
    /// Whether this target is itself an eligible recipient of spatial emissions (cell/adjacent/radius).
    /// Set <see langword="false"/> for container-only spatial rows (such as a multi-member tactical body
    /// whose living <c>bodymember</c> targets receive spatial stimuli instead).
    /// </summary>
    public bool ReceiveSpatialStimulus { get; init; } = true;

    /// <summary>
    /// Whether this target is currently concealed from player-facing visibility queries (for example an
    /// unrevealed hidden board object or one whose <c>when</c> guard is false), while still existing
    /// physically for nearby stimuli.
    /// </summary>
    public bool Concealed { get; init; } = false;

    /// <summary>Optional domain-owned payload carried between a Core provider and Core runtime services.</summary>
    public object? OwnerPayload { get; init; }

    /// <summary>Optional SDK-level callback invoked when a systemic stimulus is delivered to this target.</summary>
    public Action<WorldStimulusDelivery>? OnStimulusDelivered { get; init; }

    /// <summary>Optional SDK-level callback returning lossless active condition snapshots on an SDK-only target.</summary>
    public Func<IReadOnlyList<WorldTargetCondition>>? ReadConditions { get; init; }

    /// <summary>Optional SDK-level callback committing lossless active condition snapshots back to an SDK-only target.</summary>
    public Action<IReadOnlyList<WorldTargetCondition>>? WriteConditions { get; init; }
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
