using RustyTales.Kernel.Scripts;

namespace RustyTales.Kernel.Modules;

/// <summary>One entry of a manifest's <c>requires</c> list.</summary>
/// <param name="Id">The required module's ID.</param>
/// <param name="Range">Acceptable versions.</param>
/// <param name="Index">Position in the <c>requires</c> array, for diagnostics.</param>
/// <param name="Releases">Where the required module is published, when the entry says.</param>
public sealed record ModuleRequirement(string Id, VersionRange Range, int Index, ReleaseSource? Releases = null);

/// <summary>A module's checked <c>module.json</c>.</summary>
public sealed record ModuleManifest(
    ModuleSource Source,
    int Format,
    string Id,
    ModuleKind Kind,
    ModuleVersion Version,
    string Title,
    IReadOnlyList<ModuleRequirement> Requires,
    string Provenance,
    ReleaseSource? Releases = null,
    ModuleNative? Native = null,
    ModuleScripts? Scripts = null,
    IReadOnlyList<ModuleOption>? Options = null,
    ModuleVersion? Tales = null,
    IReadOnlyDictionary<string, ScriptSchemaType>? Schemas = null)
{
    public string ManifestPath => Source.ManifestPath;

    /// <summary>Local reusable shapes declared by this module, whether or not it has scripts.</summary>
    public IReadOnlyDictionary<string, ScriptSchemaType> SchemasOrEmpty => Schemas ?? EmptySchemas;

    private static IReadOnlyDictionary<string, ScriptSchemaType> EmptySchemas { get; } = new Dictionary<string, ScriptSchemaType>();
}
