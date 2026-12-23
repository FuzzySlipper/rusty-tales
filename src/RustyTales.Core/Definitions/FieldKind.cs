using System.Text.Json;
using RustyTales.Kernel.Definitions;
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

    /// <summary>hit.location, hit.defense: the hit location rolled for a combat strike and the defender's defense there.</summary>
    Hit = 16384,

    /// <summary>skill.level, skill.tier, skill.next_level: the ranked skill being raised in a skill raise_cost expression.</summary>
    Skill = 32768,

    /// <summary>action.charge, action.held_ms: charge fraction (0..1) and hold duration of a timed action with hold_windup.</summary>
    Action = 65536,

    /// <summary>spell.power, spell.max_power, spell.level, spell.id, spell.school: the active spell cast context.</summary>
    Spell = 131072,
}

/// <summary>
/// An expression string. <see cref="Expected"/> null means any type (it is inferred). <see cref="Never"/> also
/// takes the word "never", for a condition a ruleset has to rule out in so many words; it reads as false.
/// </summary>
public sealed record ExpressionKind(ExprType? Expected, Roots Roots, bool Never = false) : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) => Unless(value.ValueKind == JsonValueKind.String, value, path);

    public override string ScriptType(Func<string, bool> hasType) => "string";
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

        if (Roots.HasFlag(Roots.Hit))
        {
            roots.Add("hit");
        }

        if (Roots.HasFlag(Roots.Skill))
        {
            roots.Add("skill");
        }

        if (Roots.HasFlag(Roots.Action))
        {
            roots.Add("action");
        }

        if (Roots.HasFlag(Roots.Spell))
        {
            roots.Add("spell");
        }

        string reads = roots.Count == 0 ? "no reads" : "may read " + string.Join(", ", roots);
        return $"expression ({type}; {reads})" + (Never ? ", or \"never\"" : "");
    }
}

/// <summary>A whole number (&gt;= 1) or a numeric expression string that may read <see cref="Roots"/>.</summary>
public sealed record IntegerOrExpressionKind(Roots Roots) : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) =>
        Unless(value.ValueKind == JsonValueKind.String || (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _)), value, path);

    public override string Describe() => $"whole number or {new ExpressionKind(ExprType.Number, Roots).Describe()}";

    public override string ScriptType(Func<string, bool> hasType) => "number | string";
}

/// <summary>The ID of a stat: an attribute or a derived value.</summary>
public sealed record StatKind(bool AttributesOnly) : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) => Unless(value.ValueKind == JsonValueKind.String, value, path);

    public override string Describe() => AttributesOnly ? "attribute ID" : "stat ID (an attribute or derived value)";

    public override string ScriptType(Func<string, bool> hasType) => "string";
}

/// <summary>
/// The ID of a track or currency on a character. As with a <see cref="StatKind"/>, the whole module set shares these
/// IDs, so they are written without a module, the way expressions read them.
/// </summary>
public sealed record SharedIdKind(string DefinitionType) : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) => Unless(value.ValueKind == JsonValueKind.String, value, path);

    public override string Describe() => $"{DefinitionType} ID (without a module)";

    public override string ScriptType(Func<string, bool> hasType) => "string";
}

/// <summary>
/// One item entry in equipment, a pack, or a starting kit: either an item reference string
/// (<c>"module:id"</c>) or an object <c>{ "item": ref, "level"?: int, "charges"?: int, "count"?: int, "identified"?: bool, "cursed"?: bool, "state"?: { key: value } }</c> for a copy not in its start state.
/// </summary>
public sealed record ItemEntryKind : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) =>
        Unless(value.ValueKind is JsonValueKind.String or JsonValueKind.Object, value, path);

    public override string Describe() => "item reference (\"id\" or \"module:id\") or object { item, name?, unknown_name?, cost?, weight?, level?, charges?, count?, identified?, cursed?, state?, props?, spells? } setting per-copy attributes and state keys (the item definition must enable each state key used: `level` for level, `charges` for charges, `stackable`/`max_stack` for count, `unknown_name` (on the item or copy) for identified, `cursed` for cursed, or declared `item_state`)";

    public override string ScriptType(Func<string, bool> hasType) =>
        hasType("item")
            ? "Ids[\"item\"] | { item: Ids[\"item\"]; name?: string; unknown_name?: string; cost?: number; weight?: number; level?: number; count?: number; identified?: boolean; cursed?: boolean; charges?: number; state?: Record<string, number | boolean | string>; props?: Record<string, number | boolean | string>; spells?: readonly string[] }"
            : "never";
}

/// <summary>
/// A track of a character definition: its maximum as an expression worked out for each character made, or
/// <c>{ "current"?: number, "max"?: number }</c> as a character that has been played has it.
/// </summary>
public sealed record TrackEntryKind : FieldKind
{
    /// <summary>The maximum given as an expression.</summary>
    public static ExpressionKind Maximum { get; } = new(ExprType.Number, Roots.Self);

    public static ObjectKind Reading { get; } = new(
    [
        new("current", new NumberKind(), false, "Current value; without it, the track's start."),
        new("max", new NumberKind(), false, "Own maximum; needed for the level track of a character with levels, and left out where the ruleset computes it."),
    ]);

    public override string? ShapeError(JsonElement value, string path) =>
        Unless(value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Object, value, path);

    public override string Describe() => "the track's maximum as a number expression rolled for each character (\"2d8\"), or { \"current\"?: number, \"max\"?: number } for one that is always the same";

    public override string ScriptType(Func<string, bool> hasType) => "string | number | { current?: number; max?: number }";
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
        return $"modifier {{ \"stat\": stat ID, \"check\": check reference, \"track\": track reference (raises its maximum), \"damage_type\": incoming damage type tag (or \"all\"), \"outgoing_damage\": outgoing damage type tag (or \"all\"), or \"location\": hit location ID (or \"all\"), \"value\"?: number expression (may read {reads}, plus target for outgoing_damage; required for stat/check/track/location, flat damage adjustment for damage_type/outgoing_damage), \"multiplier\"?: for damage_type or outgoing_damage, number expression multiplying damage (e.g. 0.5 resist, 0 immune, 2 vulnerable, 3 dragon-slayer), \"against\"?: for check, damage_type or outgoing_damage, a boolean that may also read target (for example target.tag.dragon or item.state.*); the modifier applies only when it holds, \"when_used\"?: for item outgoing_damage modifiers, boolean restricting the modifier to attacks made with this specific item copy }}";
    }
}

/// <summary>
/// An operation: <c>{ "op": name, ...its fields }</c>. Its expressions may read
/// <see cref="Roots"/>; inside a check's outcomes they may also read check.
/// </summary>
public sealed record OperationKind(Roots Roots, IReadOnlyList<string>? Allowed = null) : FieldKind
{
    public override string? ShapeError(JsonElement value, string path) => Unless(value.ValueKind == JsonValueKind.Object, value, path);

    public override string Describe() => $"operation {{ \"op\": name, ...fields }} (see `tales schema operations`){(Allowed is null ? "" : $"; allowed: {string.Join(", ", Allowed)}; heal requires track")}";

    public override string ScriptType(Func<string, bool> hasType) => "InlineOp";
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

/// <summary>Clockwise yaw in degrees (number) or <c>"auto"</c> (faces the cell's first open side).</summary>
public sealed record MeshKitYawKind : FieldKind
{
    public override string Describe() => "number (clockwise degrees) or \"auto\"";
}

/// <summary>Corridor width in cells: whole number (1..5), [min, max] integer range drawn per link, or numeric gen expression.</summary>
public sealed record CorridorWidthKind(Roots ExpressionRoots) : FieldKind
{
    public override string Describe() => "whole number (1..5), [min, max] integer range, or numeric gen expression";
}

/// <summary>Skin layout: either a preset string (<c>"classic"</c>, <c>"full_viewport"</c>, <c>"widescreen_bar"</c>, or <c>"fps_bar"</c>) or a proportions object (with optional <c>"preset"</c>).</summary>
public sealed record SkinLayoutFieldKind(ObjectKind ObjectShape) : FieldKind
{
    public override string Describe() => "\"classic\", \"full_viewport\", \"widescreen_bar\", \"fps_bar\", or layout proportions object";
}

/// <summary>Portrait frame chrome: either a whole-overlay picture asset reference or a nine-slice <c>{ picture, slice }</c> object.</summary>
public sealed record PortraitFrameFieldKind(ReferenceKind PictureKind, ObjectKind NineSliceShape) : FieldKind
{
    public override string Describe() => "image asset ID or { picture, slice } nine-slice object";
}

/// <summary>
/// Selects an active party member: a positive 1-based whole number, optionally
/// <c>"choose"</c> (prompt the player to pick a member) or <c>"selected"</c>
/// (the last member chosen or checked).
/// </summary>
public sealed record MemberSelectorKind(bool AllowChoose, bool AllowSelected, bool AllowParty = false) : FieldKind
{
    public override string? ShapeError(JsonElement value, string path)
    {
        bool fits = value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt32(out int member) && member > 0,
            JsonValueKind.String => value.GetString() switch
            {
                "choose" => AllowChoose,
                "selected" => AllowSelected,
                "party" => AllowParty,
                _ => false,
            },
            _ => false,
        };
        return Unless(fits, value, path);
    }

    public override string ScriptType(Func<string, bool> hasType)
    {
        List<string> options = ["number"];
        if (AllowChoose) options.Add("\"choose\"");
        if (AllowSelected) options.Add("\"selected\"");
        if (AllowParty) options.Add("\"party\"");
        return string.Join(" | ", options);
    }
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
