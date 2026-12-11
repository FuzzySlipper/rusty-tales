using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Definitions;

/// <summary>Which creatures an expression may read.</summary>
[Flags]
public enum Roots
{
    None = 0,
    Self = 1,
    Target = 2,

    /// <summary>use.&lt;parameter&gt;: the parameters an action was used with.</summary>
    Use = 4,

    /// <summary>check.roll, check.total, check.target, check.margin: the check being resolved.</summary>
    Check = 8,

    /// <summary>campaign.var.&lt;name&gt;: campaign variables.</summary>
    Campaign = 16,

    /// <summary>area.var.&lt;name&gt;: variables whose values are kept separately for each area.</summary>
    Area = 1024,

    /// <summary>class.level: the creature's level in the class a modifier belongs to.</summary>
    Class = 32,

    /// <summary>outer.roll, outer.total, outer.target, outer.margin: the check a nested check was made during.</summary>
    Outer = 64,

    /// <summary>condition.&lt;value&gt;: a value the condition was applied with, inside the condition's own definition.</summary>
    Condition = 128,

    /// <summary>item.id, item.kind, item.weight, item.cost, item.tag.&lt;tag&gt;: the item an equipment rule or item counter inspects.</summary>
    Item = 256,

    /// <summary>combat.round, combat.surprise_round: the fight being resolved.</summary>
    Combat = 512,

    /// <summary>behavior.&lt;parameter&gt;: a value supplied by an authored combat behavior profile.</summary>
    Behavior = 2048,

    /// <summary>gen.width, gen.param.&lt;name&gt;, gen.count.&lt;feature&gt;: the generator canvas a layer is running on.</summary>
    Gen = 4096,

    /// <summary>cell.x, cell.terrain, cell.value.&lt;channel&gt;: the canvas cell a per-cell generator rule is looking at.</summary>
    Cell = 8192,
}

/// <summary>What a definition field accepts. <see cref="Describe"/> is the text <c>tales schema</c> shows.</summary>
public abstract record FieldKind
{
    public abstract string Describe();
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

public sealed record EnumKind(IReadOnlyList<string> Values) : FieldKind
{
    public override string Describe() => "one of " + string.Join(", ", Values.Select(value => $"\"{value}\""));
}

/// <summary>An expression string. <see cref="Expected"/> null means any type (it is inferred).</summary>
public sealed record ExpressionKind(ExprType? Expected, Roots Roots) : FieldKind
{
    public override string Describe()
    {
        string type = Expected is null ? "any type" : ExprTypes.Name(Expected.Value);
        List<string> roots = [];
        if (Roots.HasFlag(Roots.Self))
        {
            roots.Add("self");
        }

        if (Roots.HasFlag(Roots.Target))
        {
            roots.Add("target");
        }

        if (Roots.HasFlag(Roots.Use))
        {
            roots.Add("use");
        }

        if (Roots.HasFlag(Roots.Check))
        {
            roots.Add("check");
        }

        if (Roots.HasFlag(Roots.Campaign))
        {
            roots.Add("campaign.var");
        }

        if (Roots.HasFlag(Roots.Area))
        {
            roots.Add("area.var");
        }

        if (Roots.HasFlag(Roots.Class))
        {
            roots.Add("class.level");
        }

        if (Roots.HasFlag(Roots.Outer))
        {
            roots.Add("outer");
        }

        if (Roots.HasFlag(Roots.Condition))
        {
            roots.Add("condition.<value>");
        }

        if (Roots.HasFlag(Roots.Item))
        {
            roots.Add("item");
        }

        if (Roots.HasFlag(Roots.Combat))
        {
            roots.Add("combat");
        }

        if (Roots.HasFlag(Roots.Behavior))
        {
            roots.Add("behavior.<parameter>");
        }

        if (Roots.HasFlag(Roots.Gen))
        {
            roots.Add("gen");
        }

        if (Roots.HasFlag(Roots.Cell))
        {
            roots.Add("cell");
        }

        string reads = roots.Count == 0 ? "no reads" : "may read " + string.Join(", ", roots);
        return $"expression ({type}; {reads})";
    }
}

/// <summary>
/// A reference to another definition: <c>id</c> in the same module or
/// <c>module:id</c> in a required one. With <paramref name="Slot"/>, it is an
/// asset filling that media slot (<see cref="Media.Slots"/>), which decides
/// the media that fit.
/// </summary>
public sealed record ReferenceKind(string DefinitionType, string? Slot = null) : FieldKind
{
    public override string Describe() => Slot is null
        ? $"reference to a {DefinitionType} (\"id\" or \"module:id\")"
        : $"reference to an asset for a {Slot} slot (\"id\" or \"module:id\"; see `tales schema media`)";
}

/// <summary>The ID of a stat: an attribute or a derived value.</summary>
public sealed record StatKind(bool AttributesOnly) : FieldKind
{
    public override string Describe() => AttributesOnly ? "attribute ID" : "stat ID (an attribute or derived value)";
}

/// <summary>A value of <paramref name="Inner"/>'s kind, or null; for example an empty cell in a pack.</summary>
public sealed record OrNullKind(FieldKind Inner) : FieldKind
{
    public override string Describe() => $"{Inner.Describe()} or null";
}

/// <summary>
/// One item entry in equipment or a pack: either an item reference string
/// (<c>"module:id"</c>) or an object <c>{ "item": ref, "identified"?: bool, "cursed"?: bool, "charges"?: int }</c>.
/// </summary>
public sealed record ItemEntryKind : FieldKind
{
    public override string Describe() => "item reference (\"id\" or \"module:id\") or object { item, identified?, cursed?, charges? }";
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

/// <summary>
/// A stat, check, track or damage_type modifier: <c>{ "stat": id, "value": expr }</c>,
/// <c>{ "check": ref, "value": expr }</c>, <c>{ "track": ref, "value": expr }</c>, or
/// <c>{ "damage_type": tag, "value"?: expr, "multiplier"?: expr }</c>. Its expressions may read <see cref="Roots"/>.
/// </summary>
public sealed record ModifierKind(Roots Roots = Roots.Self) : FieldKind
{
    public override string Describe()
    {
        string reads = "self" + (Roots.HasFlag(Roots.Class) ? ", class.level" : "") + (Roots.HasFlag(Roots.Condition) ? ", condition.<value>" : "");
        return $"modifier {{ \"stat\": stat ID, \"check\": check reference, \"track\": track reference (raises its maximum) or \"damage_type\": damage type tag (or \"all\"), \"value\"?: number expression (may read {reads}; required for stat/check/track, flat damage adjustment for damage_type), \"multiplier\"?: for damage_type, number expression multiplying incoming damage (e.g. 0.5 resist, 0 immune, 2 vulnerable), \"against\"?: for check or damage_type, a boolean that may also read target; the modifier applies only when it holds }}";
    }
}

/// <summary>
/// An operation: <c>{ "op": name, ...its fields }</c>. Its expressions may read
/// <see cref="Roots"/>; inside a check's outcomes they may also read check.
/// </summary>
public sealed record OperationKind(Roots Roots, IReadOnlyList<string>? Allowed = null) : FieldKind
{
    public override string Describe() => $"operation {{ \"op\": name, ...fields }} (see `tales schema operations`){(Allowed is null ? "" : $"; allowed: {string.Join(", ", Allowed)}; heal requires track")}";
}

/// <summary>
/// A use of an action: <c>{ "action": ref, "name"?: text, "from_item"?: item kind, ...parameter: expression }</c>.
/// Parameters the use doesn't give come from an equipped item of the from_item kind.
/// </summary>
public sealed record UseKind : FieldKind
{
    public override string Describe()
    {
        return "use { \"action\": action reference, \"name\"?: text, \"from_item\"?: item kind, <parameter>: number expression (may read self, target or behavior.<parameter>), ... }";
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

/// <summary>Table rows: arrays of key values followed by the result value.</summary>
public sealed record TableRowsKind : FieldKind
{
    public override string Describe()
    {
        return "array of rows; each row is [key, ..., value]. Number keys are a whole number, \"a-b\" (inclusive range) or \"a+\" (a or more)";
    }
}

/// <summary>Top-level field replacements in a <c>patch</c> definition.</summary>
public sealed record PatchSetKind : FieldKind
{
    public override string Describe()
    {
        return "object mapping target_type fields to replacement values, or null to remove an optional field";
    }
}

/// <summary>
/// Selects an active party member: a positive 1-based whole number, optionally
/// <c>"choose"</c> (prompt the player to pick a member) or <c>"selected"</c>
/// (the last member chosen or checked).
/// </summary>
public sealed record MemberSelectorKind(bool AllowChoose, bool AllowSelected, bool AllowParty = false) : FieldKind
{
    public override string Describe()
    {
        List<string> options = ["positive whole number"];
        if (AllowChoose)
        {
            options.Add("\"choose\"");
        }

        if (AllowSelected)
        {
            options.Add("\"selected\"");
        }

        if (AllowParty)
        {
            options.Add("\"party\"");
        }

        return options.Count == 1 ? options[0] : string.Join(", ", options[..^1]) + " or " + options[^1];
    }
}

/// <summary>One field of a definition type or object.</summary>
public sealed record Field(string Name, FieldKind Kind, bool Required, string Description);
