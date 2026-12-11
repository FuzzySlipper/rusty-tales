using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The domains every Tales build registers, in order. Baked native module
/// domains (task 11541) are appended after these by the build's generated
/// list; nothing is discovered at run time.
/// </summary>
public static class TalesDomains
{
    /// <summary>The ID of the built-in spatial world, which a baked non-grid world replaces.</summary>
    public const string DefaultWorld = GridWorldDomain.WorldId;

    /// <summary>The built-in domains: what <c>tales</c> and the Game register.</summary>
    public static IReadOnlyList<ITalesDomain> BuiltIn { get; } =
    [
        new GenerationDomain(),
        new GridWorldDomain(),
        new VaultDomain(),
    ];

    /// <summary>The registry of <see cref="BuiltIn"/>.</summary>
    public static DomainRegistry Default { get; } = Build([]);

    /// <summary>The built-in domains followed by <paramref name="added"/>, for a build or test that bakes more.</summary>
    public static DomainRegistry Build(IEnumerable<ITalesDomain> added) => DomainRegistry.Build([.. BuiltIn, .. added], DefaultWorld);
}
