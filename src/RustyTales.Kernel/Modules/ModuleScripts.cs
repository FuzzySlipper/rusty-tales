using System.Text.Json;
using RustyTales.Kernel.Scripts;

namespace RustyTales.Kernel.Modules;

/// <summary>One declared persistent field in <c>scripts.state</c>: its name, schema type, normalized default JSON value, and whether it is kept out of the live <c>scripts</c> projection slice.</summary>
public sealed record ScriptStateField(string Name, ScriptSchemaType Type, JsonElement Default, bool Private = false);

/// <summary>One declared pure read-only query exported in <c>scripts.exports.queries</c>.</summary>
public sealed record ScriptExportQuery(string Name, ScriptRecordType Params, ScriptSchemaType Returns, string? Description = null);

/// <summary>One declared queued cross-module action exported in <c>scripts.exports.actions</c>.</summary>
public sealed record ScriptExportAction(string Name, ScriptRecordType Params, string? Description = null);

/// <summary>One declared typed post-commit event exported in <c>scripts.exports.events</c>.</summary>
public sealed record ScriptExportEvent(string Name, ScriptSchemaType Payload, string? Description = null);

/// <summary>The cross-module contract a module exports in <c>module.json</c> under <c>scripts.exports</c>.</summary>
public sealed record ModuleScriptExports(
    IReadOnlyList<ScriptExportQuery> Queries,
    IReadOnlyList<ScriptExportAction> Actions,
    IReadOnlyList<ScriptExportEvent> Events)
{
    public static ModuleScriptExports Empty { get; } = new([], [], []);

    public bool IsEmpty => Queries.Count == 0 && Actions.Count == 0 && Events.Count == 0;
}

/// <summary>
/// A reusable behavior a module declares in <c>scripts.behaviors</c> and implements with
/// <c>behavior(name, { start?, verb?, timers? })</c>: campaigns attach it to owners (board objects
/// in data, characters as a script creates them), <c>{ "id": "module:name", "config": { ... } }</c>, each attachment with its own
/// config (checked against <see cref="Config"/>) and its own persisted <see cref="State"/> and timers.
/// The declaration lives in <c>module.json</c>, so a packed module without its TypeScript still
/// describes it.
/// </summary>
/// <param name="Name">The behavior's local name; attachments name it <c>module:name</c>.</param>
/// <param name="Description">What it does, for <c>tales module inspect</c> and <c>tales.d.ts</c>.</param>
/// <param name="Owners">The owner kinds it may attach to (<see cref="OwnerKinds"/>).</param>
/// <param name="Config">The per-attachment configuration: required fields, and nullable ones that may be left out.</param>
/// <param name="State">The per-instance fields each attachment keeps in saves, with their starting values.</param>
public sealed record ScriptBehavior(
    string Name,
    string? Description,
    IReadOnlyList<string> Owners,
    ScriptRecordType Config,
    IReadOnlyList<ScriptStateField> State)
{
    /// <summary>A grid board object (an <c>area.objects</c> entry, or one <c>spawn_object</c> made).</summary>
    public const string BoardObjectOwner = "board_object";

    /// <summary>A character, by its permanent ID (attached with <c>create_character</c>).</summary>
    public const string CharacterOwner = "character";

    /// <summary>The owner kinds a behavior may name in <c>owners</c>.</summary>
    public static IReadOnlyList<string> OwnerKinds { get; } = [BoardObjectOwner, CharacterOwner];

    public const string FormatDescription =
        "{ \"description\"?: text, \"owners\"?: [\"board_object\" | \"character\"], \"config\"?: { \"<field>\": <schema> }, \"state\"?: { \"<field>\": <scalar | { \"type\": <schema>, \"default\": <value> }> } }";

    /// <summary>An attachment of this behavior as campaign data writes it, built from its declared config: required fields with sample values.</summary>
    public string AttachmentExample(string moduleId)
    {
        List<string> fields = [];
        foreach (ScriptRecordField field in Config.Fields)
        {
            if (!field.Type.Nullable)
            {
                fields.Add($"\"{field.Name}\": {SampleOf(field.Type)}");
            }
        }

        string config = fields.Count == 0 ? "{}" : "{ " + string.Join(", ", fields) + " }";
        return $"{{ \"id\": \"{moduleId}:{Name}\", \"config\": {config} }}";
    }

    private static string SampleOf(ScriptSchemaType type) => type switch
    {
        ScriptPrimitiveType { Kind: ScriptPrimitive.Number } => "1",
        ScriptPrimitiveType { Kind: ScriptPrimitive.Boolean } => "true",
        ScriptPrimitiveType { Kind: ScriptPrimitive.String } => "\"text\"",
        ScriptEnumType e => JsonSerializer.Serialize(e.Values[0]),
        ScriptListType => "[]",
        ScriptMapType => "{}",
        ScriptRecordType r => "{ " + string.Join(", ", r.Fields.Where(f => !f.Type.Nullable).Select(f => $"\"{f.Name}\": {SampleOf(f.Type)}")) + " }",
        ScriptTaggedType t => SampleOf(t.Variants.Values.First()),
        _ => "null",
    };
}

/// <summary>
/// A simulation a module declares in <c>scripts.simulations</c> and implements with
/// <c>simulation(name, { wake(group) { ... } })</c>: the shape of the state each of its groups
/// keeps in saves and of the messages they take. The game starts groups with <c>start_group</c>;
/// Tales wakes each one when it is due.
/// </summary>
/// <param name="Name">The simulation's local name; other modules name it <c>module:name</c>.</param>
/// <param name="State">The record each group keeps.</param>
/// <param name="Message">What <c>send</c> delivers to a group, or null when its groups take no messages.</param>
/// <param name="Description">What it does, for <c>tales module inspect</c> and <c>tales.d.ts</c>.</param>
public sealed record ScriptSimulation(string Name, ScriptRecordType State, ScriptSchemaType? Message = null, string? Description = null)
{
    public const string FormatDescription =
        "{ \"state\": <record schema, or the name of one in schemas>, \"message\"?: <schema, or the name of one in schemas>, \"description\"?: text }";
}

/// <summary>
/// A module's <c>scripts</c> section: its TypeScript files, the state they
/// keep, and any typed cross-module queries, actions and events they export.
/// Tools (<c>tales module validate</c>, <c>pack</c>, <c>workspace build</c>)
/// typecheck and compile each file into <see cref="OutDirectory"/>; the Game
/// and <c>tales play</c> load only that JavaScript.
/// </summary>
/// <param name="Files">The TypeScript files, each under <c>scripts/</c> and ending in <c>.ts</c>, in the order they run.</param>
/// <param name="State">The fields the scripts keep in saves, in declared order, each with its schema type and normalized starting value.</param>
/// <param name="Exports">Optional typed queries, actions and events exported to directly-dependent modules.</param>
/// <param name="Behaviors">Reusable behaviors campaigns attach to owners in data, each with its config and per-instance state.</param>
/// <param name="CharacterData">The typed data the scripts may attach to any character, each with the value an attachment starts with when none is given.</param>
/// <param name="Simulations">Simulations whose groups Tales wakes when they are due, each with the shape of its state and messages.</param>
public sealed record ModuleScripts(
    IReadOnlyList<string> Files,
    IReadOnlyList<ScriptStateField> State,
    ModuleScriptExports? Exports = null,
    IReadOnlyList<ScriptBehavior>? Behaviors = null,
    IReadOnlyList<ScriptStateField>? CharacterData = null,
    IReadOnlyList<ScriptSimulation>? Simulations = null)
{
    /// <summary>The character data the module declares, or none.</summary>
    public IReadOnlyList<ScriptStateField> CharacterDataOrEmpty => CharacterData ?? [];

    /// <summary>The module's declared simulations, or none.</summary>
    public IReadOnlyList<ScriptSimulation> SimulationsOrEmpty => Simulations ?? [];

    /// <summary>The module's declared behaviors, or none.</summary>
    public IReadOnlyList<ScriptBehavior> BehaviorsOrEmpty => Behaviors ?? [];

    /// <summary>The module's declared exports, or <see cref="ModuleScriptExports.Empty"/> when none are declared.</summary>
    public ModuleScriptExports ExportsOrEmpty => Exports ?? ModuleScriptExports.Empty;

    /// <summary>The folder holding a module's TypeScript.</summary>
    public const string Directory = "scripts";

    /// <summary>Where the compiled JavaScript goes, beside the sources; ignored by git, and part of the module's bundle.</summary>
    public const string OutDirectory = "scripts/out";

    /// <summary>Compiled script surface stamp packed beside the JS files so older Tales binaries fail fast at load time.</summary>
    public const string CompiledMetadataPath = OutDirectory + "/compiled.json";

    public const string FormatDescription =
        "{ \"files\": [\"scripts/<name>.ts\", ...], \"state\"?: { \"<field>\": <scalar | { \"type\": <schema>, \"default\": <value>, \"private\"?: boolean }>, ... }, \"exports\"?: { \"queries\"?: ..., \"actions\"?: ..., \"events\"?: ... }, \"character_data\"?: { \"<name>\": { \"type\": <schema>, \"default\": <value> }, ... }, \"behaviors\"?: { \"<name>\": " + ScriptBehavior.FormatDescription + " }, \"simulations\"?: { \"<name>\": " + ScriptSimulation.FormatDescription + " } }";

    /// <summary>The compiled JavaScript of <paramref name="file"/>: <c>scripts/drill.ts</c> → <c>scripts/out/drill.js</c>.</summary>
    public static string CompiledPath(string file) => $"{OutDirectory}/{file[(Directory.Length + 1)..^3]}.js";

    /// <summary>Formats <see cref="CompiledMetadataPath"/> recording the Tales version that compiled the module's scripts.</summary>
    public static string FormatCompiledMetadata(ModuleVersion tales) =>
        $"{{\n  \"tales\": \"{tales}\"\n}}\n";

    /// <summary>Reads the minimum Tales version stamped in <see cref="CompiledMetadataPath"/>.</summary>
    public static bool TryReadCompiledTalesVersion(string json, out ModuleVersion version)
    {
        version = default;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("tales", out JsonElement el)
                && el.ValueKind == JsonValueKind.String
                && ModuleVersion.TryParse(el.GetString()!, out version);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Whether <paramref name="file"/> is a TypeScript path under <c>scripts/</c> and outside <c>scripts/out/</c>.</summary>
    public static bool IsSourcePath(string file) =>
        file.StartsWith(Directory + "/", StringComparison.Ordinal)
        && !file.StartsWith(OutDirectory + "/", StringComparison.Ordinal)
        && file.EndsWith(".ts", StringComparison.Ordinal)
        && !file.EndsWith(".d.ts", StringComparison.Ordinal)
        && !file.Contains("..", StringComparison.Ordinal)
        && !file.Contains('\\', StringComparison.Ordinal);

    /// <summary>Whether <paramref name="name"/> is a state field name: a lowercase letter, then lowercase letters, digits and underscores.</summary>
    public static bool IsFieldName(string name) =>
        name.Length > 0 && char.IsAsciiLetterLower(name[0]) && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_');
}
