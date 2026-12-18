using System.Text.Json;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Kernel.Modules;

/// <summary>
/// A module's <c>scripts</c> section: its TypeScript files and the state they
/// keep. Tools (<c>tales module validate</c>, <c>pack</c>, <c>workspace build</c>)
/// typecheck and compile each file into <see cref="OutDirectory"/>; the Game
/// and <c>tales play</c> load only that JavaScript.
/// </summary>
/// <param name="Files">The TypeScript files, each under <c>scripts/</c> and ending in <c>.ts</c>, in the order they run.</param>
/// <param name="State">The fields the scripts keep in saves, in declared order, each with its starting value, whose type is the field's type.</param>
public sealed record ModuleScripts(IReadOnlyList<string> Files, IReadOnlyList<(string Name, Value Start)> State)
{
    /// <summary>The folder holding a module's TypeScript.</summary>
    public const string Directory = "scripts";

    /// <summary>Where the compiled JavaScript goes, beside the sources; ignored by git, and part of the module's bundle.</summary>
    public const string OutDirectory = "scripts/out";

    /// <summary>Compiled script surface stamp packed beside the JS files so older Tales binaries fail fast at load time.</summary>
    public const string CompiledMetadataPath = OutDirectory + "/compiled.json";

    public const string FormatDescription =
        "{ \"files\": [\"scripts/<name>.ts\", ...], \"state\": { \"<field>\": <starting number, boolean or string>, ... } }";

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
