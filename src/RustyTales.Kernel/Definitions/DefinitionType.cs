namespace RustyTales.Kernel.Definitions;

/// <summary>
/// A kind of definition a module file can declare with its <c>type</c> field:
/// its fields, which module kinds may define it, and a valid example.
/// </summary>
public sealed record DefinitionType(
    string Name,
    string Description,
    IReadOnlyList<Field> Fields,
    string Example)
{
    /// <summary>
    /// Fields that are objects whose own fields <c>extends</c> and <c>patch</c> take one at a time, as they take
    /// a definition's other fields.
    /// </summary>
    public IReadOnlyList<string> Blocks { get; init; } = [];

    /// <summary>The name of the type that changes another module's definition; it takes no <c>extends</c>.</summary>
    public const string PatchName = "patch";

    /// <summary>Fields every definition has, before the type's own fields.</summary>
    public static IReadOnlyList<Field> CommonFields { get; } =
    [
        new("type", new TextKind(), true, "The definition type, for example \"class\"."),
        new("id", new TextKind(), true, $"Local ID: {DefinitionIds.FormatDescription}. Other modules refer to it as \"module:id\"."),
    ];

    /// <summary>Optional inheritance field accepted on every non-patch definition.</summary>
    public static Field ExtendsField { get; } = new(
        "extends",
        new TextKind(),
        false,
        "Optional ID (\"id\" or \"module:id\") of another definition of the same type to inherit top-level fields from. Fields set here replace the parent's; set an optional field to null to remove it. A character's blocks (vitals, combat, ...) are inherited field by field in the same way.");

    /// <summary>Optional opaque JSON metadata bag accepted on every non-patch definition.</summary>
    public static Field MetaField { get; } = new(
        "meta",
        new JsonObjectKind(),
        false,
        "Optional module-authored metadata object (arbitrary JSON object) readable by scripts via def(type, id).meta.");

    /// <summary>All fields accepted on a definition of <paramref name="type"/>.</summary>
    public static IReadOnlyList<Field> FieldsFor(DefinitionType type)
    {
        return type.Name == DefinitionType.PatchName
            ? [.. CommonFields, .. type.Fields]
            : [.. CommonFields, ExtendsField, MetaField, .. type.Fields];
    }
}

public static class DefinitionIds
{
    public const string FormatDescription =
        "lowercase letters, digits and underscores, starting with a letter, for example \"fighter\" or \"save_spell\"";

    public static bool IsValid(string id)
    {
        if (id.Length == 0 || id[0] is < 'a' or > 'z')
        {
            return false;
        }

        return id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_');
    }
}
