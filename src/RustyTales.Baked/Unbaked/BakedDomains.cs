namespace RustyTales.Baked;

/// <summary>
/// The native module domains this build bakes in: none. A build with
/// TalesWorkspaces set compiles a generated list in place of this one
/// (see Baking.targets).
/// </summary>
public static class BakedDomains
{
    public static IReadOnlyList<RustyTales.Sdk.ITalesDomain> All { get; } = [];

    /// <summary>Each baked module's ID and version, and the domain it bakes.</summary>
    public static IReadOnlyList<BakedModule> Modules { get; } = [];
}
