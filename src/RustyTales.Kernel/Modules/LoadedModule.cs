namespace RustyTales.Kernel.Modules;

/// <summary>A requirement and the version the resolver picked for it.</summary>
public sealed record ResolvedRequirement(string Id, VersionRange Range, ModuleVersion Version);

/// <summary>A module in a resolved set, with what each of its requirements resolved to.</summary>
public sealed record LoadedModule(ModuleManifest Manifest, IReadOnlyList<ResolvedRequirement> Requires);
