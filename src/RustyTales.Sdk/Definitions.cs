using System.Text.Json;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;

namespace RustyTales.Sdk;

/// <summary>
/// A kind of a definition type whose <c>kind</c> field picks its fields, such
/// as one kind of <c>event</c>. <paramref name="Run"/>, when given, runs a
/// definition of this kind when the host reaches it (an event chain reaching
/// the event), and returns the definition to run next, or null to stop or wait.
/// </summary>
public sealed record DefinitionKind(string OfType, DefinitionType Shape, Func<DomainContext, IDefinition, IDefinition?>? Run = null);

/// <summary>Finds definitions in the loaded module set.</summary>
public interface IDefinitionLookup
{
    /// <summary>The definition of <paramref name="type"/> named by <paramref name="qualifiedId"/> (<c>module:id</c>), or null.</summary>
    IDefinition? Find(string type, string qualifiedId);

    /// <summary>Every loaded definition of <paramref name="type"/>, in load order.</summary>
    IReadOnlyList<IDefinition> OfType(string type);

    /// <summary>The definition the reference at <paramref name="localPath"/> in <paramref name="from"/> names; module loading already checked it.</summary>
    IDefinition Reference(IDefinition from, string localPath);

    /// <summary>
    /// The resolved definition for a value reference at <paramref name="localPath"/> in
    /// <paramref name="from"/> (excluding map-key references), or null when <paramref name="localPath"/>
    /// is not a value reference site.
    /// </summary>
    IDefinition? TryReferenceValue(IDefinition from, string localPath) => null;

    /// <summary>The loaded modules' scripts, when available (used by save loading to validate and evolve persisted script state).</summary>
    Scripts.ScriptSet? Scripts => null;

    /// <summary>The registered domains, when available (used by save loading to find the simulations they declare).</summary>
    DomainRegistry? Domains => null;
}

/// <summary>
/// A check on one definition right after its fields read cleanly: the
/// reader hook for rules the field kinds can't say. Report with
/// <paramref name="report"/>(local JSON path, message).
/// </summary>
public delegate void DefinitionReadCheck(IDefinition definition, Action<string, string> report);

/// <summary>
/// A check across the whole module set, run once every definition reads and
/// every reference resolves, for rules that span definitions.
/// </summary>
public delegate void DefinitionSetCheck(IDefinitionLookup definitions, Action<ModuleDiagnostic> report);

/// <summary>A per-definition reader hook for one type (or one kind, as <c>event/vault</c>).</summary>
public sealed record DefinitionReadHook(string Type, string? Kind, string Rule, DefinitionReadCheck Check);

/// <summary>Reads one field of a definition's JSON with defaults, for domain code.</summary>
public static class DefinitionJson
{
    public static string? Text(IDefinition definition, string field) =>
        definition.Json.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
