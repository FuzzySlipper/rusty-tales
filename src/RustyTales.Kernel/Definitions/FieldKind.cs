namespace RustyTales.Kernel.Definitions;

/// <summary>What a definition field accepts. <see cref="Describe"/> is the text <c>tales schema</c> shows.</summary>
public abstract record FieldKind
{
    public abstract string Describe();

    /// <summary>Optional TypeScript type override emitted in <c>tales.d.ts</c>; null uses the default mapping.</summary>
    public virtual string? ScriptType(Func<string, bool> hasType) => null;
}

/// <summary>A named TypeScript union/interface emitted in <c>tales.d.ts</c> (such as <c>InlineOp</c> or <c>InlineEvent</c>).</summary>
public sealed record TypeNameKind(string TypeName, string DescriptionText) : FieldKind
{
    public override string Describe() => DescriptionText;

    public override string ScriptType(Func<string, bool> hasType) => TypeName;
}

public sealed record TextKind : FieldKind
{
    public override string Describe() => "text";
}

public sealed record BooleanKind : FieldKind
{
    public override string Describe() => "true or false";
}

public sealed record IntegerKind : FieldKind
{
    public override string Describe() => "whole number";
}

public sealed record NumberKind : FieldKind
{
    public override string Describe() => "number";
}

/// <summary>A plain value: a number, true or false, or text (a script operation's value for a typed target, such as a variable).</summary>
public sealed record ScalarKind : FieldKind
{
    public override string Describe() => "number, true or false, or text";
}

public sealed record EnumKind(IReadOnlyList<string> Values) : FieldKind
{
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
    public override string Describe() => Slot is null
        ? $"reference to a {DefinitionType} (\"id\" or \"module:id\")"
        : $"reference to an asset for a {Slot} slot (\"id\" or \"module:id\"; see `tales schema media`)";
}

/// <summary>A value of <paramref name="Inner"/>'s kind, or null; for example an empty cell in a pack.</summary>
public sealed record OrNullKind(FieldKind Inner) : FieldKind
{
    public override string Describe() => $"{Inner.Describe()} or null";
}

public sealed record ListKind(FieldKind Item, int? Count = null) : FieldKind
{
    public override string Describe()
    {
        string count = Count is null ? "" : $" of exactly {Count}";
        return $"array{count} of {Item.Describe()}";
    }
}

/// <summary>An object whose keys are references or stat IDs.</summary>
public sealed record MapKind(FieldKind Key, FieldKind Value) : FieldKind
{
    public override string Describe() => $"object mapping {Key.Describe()} to {Value.Describe()}";
}

public sealed record ObjectKind(IReadOnlyList<Field> Fields) : FieldKind
{
    public override string Describe()
    {
        return "object { " + string.Join(", ", Fields.Select(field => field.Required ? field.Name : field.Name + "?")) + " }";
    }
}

/// <summary>A value that may be either text (a shorthand path or ID) or an object matching <paramref name="Fields"/>.</summary>
public sealed record TextOrObjectKind(IReadOnlyList<Field> Fields) : FieldKind
{
    public override string Describe()
    {
        return "text or object { " + string.Join(", ", Fields.Select(field => field.Required ? field.Name : field.Name + "?")) + " }";
    }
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
public sealed record Field(string Name, FieldKind Kind, bool Required, string Description);
