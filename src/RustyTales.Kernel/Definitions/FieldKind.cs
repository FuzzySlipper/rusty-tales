using System.Text.Json;

namespace RustyTales.Kernel.Definitions;

/// <summary>What a definition field accepts. <see cref="Describe"/> is the text <c>tales schema</c> shows.</summary>
public abstract record FieldKind
{
    public abstract string Describe();

    /// <summary>Optional TypeScript type override emitted in <c>tales.d.ts</c>; null uses the default mapping.</summary>
    public virtual string? ScriptType(Func<string, bool> hasType) => null;

    /// <summary>
    /// What is wrong with the JSON shape of <paramref name="value"/>, found at <paramref name="path"/>, or null when it fits.
    /// It agrees with the type <c>tales.d.ts</c> gives the field. Whether a reference, an expression or an inline
    /// operation is a good one is left to what uses it.
    /// </summary>
    public virtual string? ShapeError(JsonElement value, string path) => null;

    /// <summary>Null when the value <paramref name="fits"/>, or what this kind takes and what was given.</summary>
    protected string? Unless(bool fits, JsonElement value, string path)
    {
        if (fits)
        {
            return null;
        }

        string given = value.GetRawText();
        return $"{path} must be {Describe()}, not {(given.Length > 80 ? given[..77] + "..." : given)}";
    }
}

/// <summary>A named TypeScript union/interface emitted in <c>tales.d.ts</c> (such as <c>InlineOp</c> or <c>InlineEvent</c>).</summary>
/// <param name="Given">The JSON it is written as, or null for any.</param>
public sealed record TypeNameKind(string TypeName, string DescriptionText, JsonValueKind? Given = JsonValueKind.Object) : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) => Unless(Given is null || value.ValueKind == Given, value, path);

    public override string Describe() => DescriptionText;

    public override string ScriptType(Func<string, bool> hasType) => TypeName;
}

public sealed record TextKind : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) => Unless(value.ValueKind == JsonValueKind.String, value, path);

    public override string Describe() => "text";
}

public sealed record BooleanKind : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) =>
        Unless(value.ValueKind is JsonValueKind.True or JsonValueKind.False, value, path);

    public override string Describe() => "true or false";
}

public sealed record IntegerKind : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) =>
        Unless(value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _), value, path);

    public override string Describe() => "whole number";
}

/// <summary>A script operation's whole number, given as itself or as a number expression in text (<c>"2d4"</c>).</summary>
public sealed record WholeNumberOrExpressionKind : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) =>
        Unless(value.ValueKind == JsonValueKind.String || (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _)), value, path);

    public override string Describe() => "whole number, or a number expression as text";

    public override string ScriptType(Func<string, bool> hasType) => "number | string";
}

public sealed record NumberKind : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) =>
        Unless(value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out _), value, path);

    public override string Describe() => "number";
}

/// <summary>A plain value: a number, true or false, or text (a script operation's value for a typed target, such as a variable).</summary>
public sealed record ScalarKind : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) =>
        Unless(value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.String, value, path);

    public override string Describe() => "number, true or false, or text";
}

public sealed record EnumKind(IReadOnlyList<string> Values) : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) =>
        Unless(value.ValueKind == JsonValueKind.String && Values.Contains(value.GetString()!), value, path);

    public override string Describe() => "one of " + string.Join(", ", Values.Select(value => $"\"{value}\""));
}

/// <summary>
/// A reference to another definition: <c>id</c> in the same module or
/// <c>module:id</c> in a required one. With <paramref name="Slot"/>, it is an
/// asset filling that media slot (<c>tales schema media</c>), which decides
/// the media that fit.
/// </summary>
public sealed record ReferenceKind(string DefinitionType, string? Slot = null) : FieldKind
{
    /// <summary>Whether it names a sound, which may be a bank of them as well as one audio asset.</summary>
    public bool IsSound => DefinitionType == "asset" && Slot == "sound";

    /// <summary>The types of definition it may name.</summary>
    public IReadOnlyList<string> DefinitionTypes => IsSound ? [DefinitionType, "sound_bank"] : [DefinitionType];

    public override string? ShapeError(JsonElement value, string path) => Unless(value.ValueKind == JsonValueKind.String, value, path);

    public override string Describe() => Slot is null
        ? $"reference to a {DefinitionType} (\"id\" or \"module:id\")"
        : $"reference to an asset for a {Slot} slot (\"id\" or \"module:id\"; see `tales schema media`)";
}

/// <summary>A value of <paramref name="Inner"/>'s kind, or null; for example an empty cell in a pack.</summary>
public sealed record OrNullKind(FieldKind Inner) : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) => value.ValueKind == JsonValueKind.Null ? null : Inner.ShapeError(value, path);

    public override string Describe() => $"{Inner.Describe()} or null";
}

public sealed record ListKind(FieldKind Item, int? Count = null) : FieldKind
{
    public override string? ShapeError(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.Array || (Count is int count && value.GetArrayLength() != count))
        {
            return Unless(false, value, path);
        }

        return value.EnumerateArray().Select((item, index) => Item.ShapeError(item, $"{path}[{index}]")).FirstOrDefault(error => error is not null);
    }

    public override string Describe()
    {
        string count = Count is null ? "" : $" of exactly {Count}";
        return $"array{count} of {Item.Describe()}";
    }
}

/// <summary>An object whose keys are references or stat IDs.</summary>
public sealed record MapKind(FieldKind Key, FieldKind Value) : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) =>
        value.ValueKind == JsonValueKind.Object
            ? value.EnumerateObject().Select(entry => Value.ShapeError(entry.Value, $"{path}.{entry.Name}")).FirstOrDefault(error => error is not null)
            : Unless(false, value, path);

    public override string Describe() => $"object mapping {Key.Describe()} to {Value.Describe()}";
}

public sealed record ObjectKind(IReadOnlyList<Field> Fields) : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) =>
        value.ValueKind == JsonValueKind.Object ? Field.ShapeError(Fields, value, path) : Unless(false, value, path);

    public override string Describe()
    {
        return "object { " + string.Join(", ", Fields.Select(field => field.Required ? field.Name : field.Name + "?")) + " }";
    }
}

/// <summary>A value that may be either text (a shorthand path or ID) or an object matching <paramref name="Fields"/>.</summary>
public sealed record TextOrObjectKind(IReadOnlyList<Field> Fields) : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) => value.ValueKind switch
    {
        JsonValueKind.String => null,
        JsonValueKind.Object => Field.ShapeError(Fields, value, path),
        _ => Unless(false, value, path),
    };

    public override string Describe()
    {
        return "text or object { " + string.Join(", ", Fields.Select(field => field.Required ? field.Name : field.Name + "?")) + " }";
    }
}

/// <summary>A value that may be either text (a single name) or an array of <paramref name="Item"/>.</summary>
public sealed record TextOrListKind(FieldKind Item) : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) => value.ValueKind switch
    {
        JsonValueKind.String => null,
        JsonValueKind.Array => new ListKind(Item).ShapeError(value, path),
        _ => Unless(false, value, path),
    };

    public override string Describe() => $"text or array of {Item.Describe()}";
}

/// <summary>
/// An object whose <paramref name="Tag"/> field names its shape among
/// <paramref name="Shapes"/>, such as a generator layer (<c>"step"</c>) or a
/// noise (<c>"kind"</c>). The shapes are read lazily, so a shape may contain
/// its own kind (a noise wrapping another noise).
/// </summary>
/// <param name="What">What one of these is, for messages: "a generator layer".</param>
/// <param name="Topic">The <c>tales schema</c> topic that lists the shapes.</param>
public sealed record TaggedKind(string Tag, string What, Func<IReadOnlyList<DefinitionType>> Shapes, string Topic, IReadOnlyList<Field>? Common = null) : FieldKind
{
    public override string Describe() => $"{What} {{ \"{Tag}\": name, ...fields }} (see `tales schema {Topic}`)";

    public DefinitionType? Find(string name) => Shapes().FirstOrDefault(shape => shape.Name == name);
}

/// <summary>An opaque JSON object (such as a definition's optional <c>meta</c> bag).</summary>
public sealed record JsonObjectKind : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) => Unless(value.ValueKind == JsonValueKind.Object, value, path);

    public override string Describe() => "JSON object";

    public override string ScriptType(Func<string, bool> hasType) => "Readonly<Record<string, unknown>>";
}

/// <summary>A typed <see cref="Scripts.ScriptSchema"/> declaration (used by <c>"type": "data"</c> definitions).</summary>
public sealed record ScriptSchemaKind : FieldKind
{
    public override string Describe() => $"script schema ({Scripts.ScriptSchema.FormatDescription})";

    public override string ScriptType(Func<string, bool> hasType) => "unknown";
}

/// <summary>Any deterministic JSON value validated dynamically against an accompanying schema (used by <c>"type": "data"</c>).</summary>
public sealed record AnyJsonKind : FieldKind
{
    public override string Describe() => "JSON value matching the declared schema";

    public override string ScriptType(Func<string, bool> hasType) => "unknown";
}

/// <summary>One field of a definition type or object.</summary>
public sealed record Field(string Name, FieldKind Kind, bool Required, string Description)
{
    /// <summary>
    /// The first thing wrong with the shape of <paramref name="json"/>, an object with <paramref name="fields"/>: a field
    /// that isn't one of them, one of the wrong kind, or a required one left out. Null when it fits.
    /// </summary>
    /// <param name="path">Where the object is.</param>
    /// <param name="tag">The field naming which shape the object has, such as an operation's <c>op</c>.</param>
    public static string? ShapeError(IReadOnlyList<Field> fields, JsonElement json, string path = "$", string? tag = null)
    {
        foreach (JsonProperty given in json.EnumerateObject())
        {
            Field? field = fields.FirstOrDefault(candidate => candidate.Name == given.Name);
            if (field is null && given.Name != tag)
            {
                return $"{path}.{given.Name}: '{given.Name}' isn't a field here. Fields: {string.Join(", ", fields.Where(candidate => candidate.Name != tag).Select(candidate => candidate.Name))}";
            }

            if (field?.Kind.ShapeError(given.Value, $"{path}.{given.Name}") is string error)
            {
                return error;
            }
        }

        return fields.FirstOrDefault(field => field.Required && field.Name != tag && !json.TryGetProperty(field.Name, out _)) is Field missing
            ? $"{path}: missing required field \"{missing.Name}\": {missing.Kind.Describe()}"
            : null;
    }
}
