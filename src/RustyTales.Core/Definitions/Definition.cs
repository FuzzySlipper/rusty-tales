using System.Text.Json;
using RustyTales.Kernel.Definitions;

namespace RustyTales.Core.Definitions;

/// <summary>An expression found in a definition, checked once the whole module set is known.</summary>
public sealed record ExpressionSite(string JsonPath, string Text, ExpressionKind Kind, string? SourceModule = null);

/// <summary>A reference found in a definition: a <see cref="ReferenceKind"/>, a <see cref="StatKind"/> or a <see cref="SharedIdKind"/>.</summary>
public sealed record ReferenceSite(string JsonPath, string Text, FieldKind Kind, string? SourceModule = null, bool IsMapKey = false);

/// <summary>Where a field of a composed or lowered definition came from (its authoring module and diagnostic source).</summary>
public sealed record FieldOrigin(
    string Module,
    string File,
    string RootPath,
    string? FieldPrefix = null,
    bool AttributeErrorsToOrigin = false,
    string? ExactPath = null)
{
    public string FormatPath(string localPath)
    {
        if (ExactPath is not null)
        {
            return Definition.CombinePath(RootPath, ExactPath);
        }

        string withPrefix = FieldPrefix is null
            ? localPath
            : localPath == "$"
                ? FieldPrefix
                : localPath.StartsWith('$')
                    ? $"{FieldPrefix}{localPath[1..]}"
                    : localPath;
        return Definition.CombinePath(RootPath, withPrefix);
    }
}

/// <summary>One definition read from a module file.</summary>
public sealed class Definition(
    DefinitionType type,
    string id,
    string module,
    string file,
    JsonElement json,
    IReadOnlyList<ExpressionSite> expressions,
    IReadOnlyList<ReferenceSite> references,
    string rootPath = "$",
    IReadOnlyDictionary<string, FieldOrigin>? fieldOrigins = null) : IDefinition
{
    public DefinitionType Type { get; } = type;

    public string Id { get; } = id;

    public string Module { get; } = module;

    public string File { get; } = file;

    /// <summary>Location of this definition inside <see cref="File"/>: <c>$</c> or <c>$[i]</c>.</summary>
    public string RootPath { get; } = rootPath;

    /// <summary>The definition's JSON, checked against <see cref="Type"/>.</summary>
    public JsonElement Json { get; } = json;

    public IReadOnlyList<ExpressionSite> Expressions { get; } = expressions;

    public IReadOnlyList<ReferenceSite> References { get; } = references;

    /// <summary>Per-field authoring provenance when composed via <c>extends</c> or <c>patch</c>.</summary>
    public IReadOnlyDictionary<string, FieldOrigin>? FieldOrigins { get; } = fieldOrigins;

    public string QualifiedId => $"{Module}:{Id}";

    /// <summary>
    /// For an item: the state keys its copies carry and their start values,
    /// built-ins and declared, worked out when the rule set is built.
    /// </summary>
    internal IReadOnlyDictionary<string, Kernel.Expressions.Value>? ItemStateStart { get; set; }

    public string Name => Json.TryGetProperty("name", out JsonElement name) ? name.GetString()! : Id;

    /// <summary>The value at a dotted path of field names, such as <c>combat.actions</c>.</summary>
    public bool TryGet(string fields, out JsonElement value)
    {
        value = Json;
        foreach (string field in fields.Split('.'))
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(field, out value))
            {
                return false;
            }
        }

        return true;
    }

    public string ModuleOf(string topLevelField) =>
        FieldOrigins is not null && FieldOrigins.TryGetValue(topLevelField, out FieldOrigin? origin)
            ? origin.Module
            : Module;

    public string DiagnosticPath(string localPath) => CombinePath(RootPath, localPath);

    public (string Module, string File, string JsonPath) DiagnosticLocation(string localPath)
    {
        if (FindOrigin(FieldOrigins, localPath) is FieldOrigin origin && origin.AttributeErrorsToOrigin)
        {
            return (origin.Module, origin.File, origin.FormatPath(localPath));
        }

        return (Module, File, DiagnosticPath(localPath));
    }

    internal static FieldOrigin? FindOrigin(IReadOnlyDictionary<string, FieldOrigin>? origins, string localPath)
    {
        if (origins is null)
        {
            return null;
        }

        if (origins.TryGetValue(localPath, out FieldOrigin? exact))
        {
            return exact;
        }

        // A block's fields can each come from somewhere else, so the innermost field with an origin has it.
        string fields = "";
        FieldOrigin? innermost = null;
        for (string rest = localPath; TopLevelField(rest) is string field; rest = $"${rest[(2 + field.Length)..]}")
        {
            fields = fields.Length == 0 ? field : $"{fields}.{field}";
            innermost = origins.TryGetValue(fields, out FieldOrigin? own) ? own : innermost;
        }

        if (innermost is not null)
        {
            return innermost;
        }

        return origins.TryGetValue("$", out FieldOrigin? root) ? root : null;
    }

    internal static string? TopLevelField(string localPath)
    {
        if (!localPath.StartsWith("$.", StringComparison.Ordinal) || localPath.Length <= 2)
        {
            return null;
        }

        int end = 2;
        while (end < localPath.Length && localPath[end] != '.' && localPath[end] != '[')
        {
            end++;
        }

        return localPath[2..end];
    }

    internal static string CombinePath(string rootPath, string localPath)
    {
        if (rootPath == "$" || !localPath.StartsWith('$'))
        {
            return localPath;
        }

        return $"{rootPath}{localPath[1..]}";
    }
}
