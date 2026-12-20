using System.Text.Json;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Domains.Systemic;

/// <summary>One periodic stimulus emission authored on a <c>condition</c>.</summary>
public sealed record ConditionEmitSpec(string StimulusRef, decimal Amount, string Scope, double? Radius, string? Respect = null, string? WhenPath = null);

/// <summary>One stimulus-driven end/replacement entry authored on a <c>condition</c>.</summary>
public sealed record ConditionEndSpec(string StimulusRef, decimal AtLeast, string? BecomesRef, string? TransformTo, string? Text);

/// <summary>Optional clock-expiry transition authored on a <c>condition</c>.</summary>
public sealed record ConditionExpireSpec(string? BecomesRef, string? TransformTo, string? Text);

/// <summary>One threshold-band or accumulation entry authored on a <c>material</c>.</summary>
public sealed record MaterialCatchSpec(
    string StimulusRef,
    decimal AtLeast,
    string? BecomesRef,
    long? DurationMs,
    IReadOnlyDictionary<string, decimal>? Values,
    string? AccumulateConditionRef,
    string AccumulateValueKey,
    decimal? AccumulateBy,
    decimal? AccumulateAt,
    string? AccumulateBecomesRef,
    string? TransformTo,
    string? Text,
    string? WhenPath = null);

/// <summary>
/// Definition types and schema helpers for the structured systemic &amp; interaction layer:
/// <c>stimulus</c>, <c>material</c>, and <c>interaction</c>.
/// </summary>
public static class SystemicDefinitions
{
    public static DefinitionType Stimulus { get; } = new(
        "stimulus",
        "A declared systemic stimulus in a ruleset or extension's closed vocabulary (for example fire, water, cold, shock, smoke, wind). Builds on damage_type so spells, weapons, burning objects, and authored verbs share one delivery pipeline and modifier arithmetic.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("description", new TextKind(), false, "What this stimulus represents."),
            DefinitionTypes.Shared.Tags,
            new("default_track", new ReferenceKind("track"), false, "Optional creature track reduced when this stimulus is delivered to a creature without an explicit track (omit for non-damaging stimuli such as water or wind)."),
        ],
        """{ "type": "stimulus", "id": "fire", "name": "Fire", "default_track": "hp" }""");

    private static readonly ObjectKind MaterialCatchFieldKind = new(
    [
        new("on", new ReferenceKind("stimulus"), true, "Declared stimulus ID that triggers this entry."),
        new("at_least", new NumberKind(), true, "Minimum post-modifier stimulus amount required (highest met at_least wins; duplicate at_least for the same stimulus fails validation)."),
        new("becomes", new ReferenceKind("condition"), false, "Condition applied when this threshold band fires (skipped if the condition's exclusive slot is already occupied)."),
        new("duration_ms", new NumberKind(), false, "Optional explicit GameMs duration for becomes."),
        new("duration_seconds", new NumberKind(), false, "Optional explicit duration in game seconds for becomes."),
        new("duration_minutes", new NumberKind(), false, "Optional explicit duration in game minutes for becomes."),
        new("values", new MapKind(new TextKind(), new NumberKind()), false, "Optional numeric condition values bound when becomes is applied."),
        new("accumulate", new ReferenceKind("condition"), false, "Optional condition holding accumulated exposure progress (for example baking dough). Increments value on each delivery instead of resetting."),
        new("value", new TextKind(), false, "Numeric value key incremented by accumulate (defaults to \"progress\")."),
        new("by", new NumberKind(), false, "Optional fixed increment per delivery (defaults to the post-modifier stimulus amount)."),
        new("at", new NumberKind(), false, "Threshold value at which accumulate completes and triggers becomes_condition or transform_to."),
        new("becomes_condition", new ReferenceKind("condition"), false, "Optional condition applied when accumulate reaches at."),
        new("transform_to", new TextKind(), false, "Optional item or object ID to transform the holder into (immediately, or when accumulate reaches at)."),
        new("text", new TextKind(), false, "Optional narration emitted when this catch or accumulation completion fires."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional boolean guard evaluated against campaign/area variables before this catch fires."),
    ]);

    public static DefinitionType Material { get; } = new(
        "material",
        "Binds a static entity tag (for example flammable, wood, raw_dough, oil) to threshold-band stimulus reactions (catches) and optional damage_type modifiers. Legal in ruleset, extension, and campaign modules; co-occurring materials conflicting on the same (slot, stimulus) require declared overrides.",
        [
            new("name", new TextKind(), false, "Display name (defaults to id)."),
            new("tag", new TextKind(), true, "Static entity tag this material binds to (items, area objects, interactables, tiles, monsters, actors)."),
            new("overrides", new ListKind(new ReferenceKind("material")), false, "Declared exception edges to other material definitions when both tags co-occur on the same entity."),
            new("modifiers", new ListKind(new ModifierKind(Roots.None)), false, "Optional static damage_type modifiers contributed by this material."),
            new("catches", new ListKind(MaterialCatchFieldKind), true, "Threshold-band and accumulated-exposure transitions keyed by declared stimulus."),
        ],
        """{ "type": "material", "id": "flammable", "tag": "flammable", "catches": [{ "on": "fire", "at_least": 2, "becomes": "burning" }] }""");

    private static readonly ObjectKind EntityMatcherFieldKind = new(
    [
        new("id", new TextKind(), false, "Exact definition ID or local object/actor ID."),
        new("kind", new TextKind(), false, "Entity holder kind (built-in: item, object, actor, tile, party, body, bodymember; or any SDK-registered WorldTarget kind such as beacon)."),
        new("tags", new ListKind(new TextKind()), false, "All listed static tags must be present on the matched entity."),
        new("condition", new ReferenceKind("condition"), false, "Matched entity must currently hold this active condition."),
        new("not_condition", new ReferenceKind("condition"), false, "Matched entity must NOT currently hold this active condition."),
        new("state", new MapKind(new TextKind(), new ScalarKind()), false, "Matched item_state or object state values (compared as text/boolean/number)."),
        new("reach", new NumberKind(), false, "Optional maximum reach from the party to this target (Manhattan cells on grid areas, 3D units on continuous areas; 0 = same cell, 1 = adjacent)."),
        new("facing", new BooleanKind(), false, "If true, the party must be facing toward this target's cell (no-op when on the same cell)."),
        new("los", new BooleanKind(), false, "If true, line of sight from the party's cell to this target's cell must be unobstructed by walls, closed doors, or sight-blocking tiles."),
    ]);

    private static readonly ObjectKind InteractionOpFieldKind = new(
    [
        new("op", new EnumKind(["deliver_stimulus", "apply_condition", "remove_condition", "transform_item", "remove_object", "put_in_container", "take_from_container", "set_state", "set_item_state", "spend_charge", "set_lock", "give_item", "take_item", "set_var", "text", "event"]), true, "Interaction operation."),
        new("to", new EnumKind(["target", "subject", "actor", "self", "contents", "cell", "adjacent"]), false, "Recipient of this operation (defaults to \"target\"; for spend_charge defaults to \"subject\" when a subject is present)."),
        new("stimulus", new ReferenceKind("stimulus"), false, "Declared stimulus ID for deliver_stimulus."),
        new("amount", new NumberKind(), false, "Stimulus magnitude for deliver_stimulus, or charge count to spend for spend_charge (defaults to 1)."),
        new("condition", new ReferenceKind("condition"), false, "Condition ID for apply_condition / remove_condition."),
        new("duration_ms", new NumberKind(), false, "Optional GameMs duration for apply_condition."),
        new("duration_seconds", new NumberKind(), false, "Optional duration in seconds for apply_condition."),
        new("duration_minutes", new NumberKind(), false, "Optional duration in minutes for apply_condition."),
        new("values", new MapKind(new TextKind(), new NumberKind()), false, "Optional condition values for apply_condition."),
        new("item", new ReferenceKind("item"), false, "Item ID for transform_item / give_item / take_item."),
        new("place", new TextKind(), false, "Optional opaque EntityPlace key for take_from_container, set_item_state, or take_item."),
        new("empty_transform_to", new ReferenceKind("item"), false, "Optional item ID to transform the item into when spend_charge reduces its charges to 0."),
        new("consume_when_empty", new BooleanKind(), false, "If true, removes the item copy when spend_charge reduces its charges to 0."),
        new("count", new IntegerKind(), false, "Item count for give_item / take_item (defaults to 1)."),
        new("key", new TextKind(), false, "Object/item state key for set_state / set_item_state, or variable ID for set_var."),
        new("value", new ScalarKind(), false, "Value (text, number, or boolean) for set_state / set_item_state / set_var."),
        new("locked", new BooleanKind(), false, "Lock flag for set_lock."),
        new("text", new TextKind(), false, "Narration line for text op."),
        new("event", new ReferenceKind("event"), false, "Event ID for event op."),
    ]);

    public static DefinitionType Interaction { get; } = new(
        "interaction",
        "An authored verb or verb-pair interaction rule (`<verb> <target>`, `use <subject> on <target>`, `put <subject> in <target>`, etc.) over items, objects, actors, tiles, and party members. Overlapping rules must declare explicit `overrides` (Catala-style) or fail validation.",
        [
            new("verb", new TextKind(), false, "Primary lowercase verb (for example \"use\", \"put\", \"light\", \"douse\", \"pour\"). Give verb or verbs."),
            new("verbs", new ListKind(new TextKind()), false, "Multiple canonical lowercase verbs handled by this rule."),
            new("aliases", new ListKind(new TextKind()), false, "Extra verb synonyms matched by the parser."),
            new("label", new TextKind(), false, "Optional short player-facing action chip label."),
            new("subject", EntityMatcherFieldKind, false, "Optional matcher for the item/tool in binary commands (`use <subject> on <target>`, `put <subject> in <target>`)."),
            new("target", EntityMatcherFieldKind, true, "Matcher for the target entity."),
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional boolean guard expression (evaluated at dispatch; overlapping patterns still require declared overrides)."),
            new("overrides", new ListKind(new TextKind()), false, "Declared exception edges naming interaction rule IDs or lowered inline groups (`inline:<area>:<object>:<verb>`) that this rule overrides."),
            new("consume_subject", new BooleanKind(), false, "If true, consumes one copy of the matched subject item after executing."),
            new("text", new TextKind(), false, "Optional narration template supporting {subject.name}, {target.name}, and {actor.name}."),
            new("operations", new ListKind(InteractionOpFieldKind), false, "Ordered operations executed when this rule runs."),
            new("handler", new TextKind(), false, "Optional module-qualified TypeScript handler ID answered by `hook(\"interaction.handle\", q => ...)`."),
        ],
        """{ "type": "interaction", "id": "light_with_flint", "verb": "use", "subject": { "kind": "item", "tags": ["igniter"] }, "target": { "tags": ["flammable"] }, "operations": [{ "op": "deliver_stimulus", "to": "target", "stimulus": "fire", "amount": 2 }], "text": "Sparks leap from {subject.name} onto {target.name}." }""");

    /// <summary>Returns the periodic emission interval in milliseconds declared on a condition, or null.</summary>
    public static long? EmitIntervalMsOf(Definition condition)
    {
        if (condition.Json.TryGetProperty("every_ms", out JsonElement ms) && ms.ValueKind == JsonValueKind.Number)
        {
            return (long)Math.Ceiling(ms.GetDouble());
        }

        if (condition.Json.TryGetProperty("every_seconds", out JsonElement sec) && sec.ValueKind == JsonValueKind.Number)
        {
            return (long)Math.Ceiling(sec.GetDouble() * 1000.0);
        }

        if (condition.Json.TryGetProperty("every_minutes", out JsonElement min) && min.ValueKind == JsonValueKind.Number)
        {
            return (long)Math.Ceiling(min.GetDouble() * 60_000.0);
        }

        return null;
    }

    /// <summary>Returns the default clock expiry duration in milliseconds declared on a condition (evaluating <c>after_value</c> against <paramref name="values"/>), or null.</summary>
    public static long? DefaultDurationMsOf(Definition condition, IReadOnlyDictionary<string, decimal>? values = null)
    {
        if (condition.Json.TryGetProperty("after_ms", out JsonElement ms) && ms.ValueKind == JsonValueKind.Number)
        {
            return (long)Math.Ceiling(ms.GetDouble());
        }

        if (condition.Json.TryGetProperty("after_seconds", out JsonElement sec) && sec.ValueKind == JsonValueKind.Number)
        {
            return (long)Math.Ceiling(sec.GetDouble() * 1000.0);
        }

        if (condition.Json.TryGetProperty("after_minutes", out JsonElement min) && min.ValueKind == JsonValueKind.Number)
        {
            return (long)Math.Ceiling(min.GetDouble() * 60_000.0);
        }

        if (condition.Json.TryGetProperty("after_value", out JsonElement valKeyEl) && valKeyEl.ValueKind == JsonValueKind.String)
        {
            string key = valKeyEl.GetString()!;
            decimal? rawVal = null;
            if (values is not null && values.TryGetValue(key, out decimal bound))
            {
                rawVal = bound;
            }
            else if (condition.Json.TryGetProperty("values", out JsonElement defs)
                && defs.ValueKind == JsonValueKind.Object
                && defs.TryGetProperty(key, out JsonElement defEl)
                && defEl.ValueKind == JsonValueKind.Number)
            {
                rawVal = defEl.GetDecimal();
            }

            if (rawVal is decimal amount && amount > 0m)
            {
                string unit = condition.Json.TryGetProperty("after_value_unit", out JsonElement uEl) && uEl.ValueKind == JsonValueKind.String
                    ? uEl.GetString()!
                    : "minutes";
                double scale = unit switch
                {
                    "ms" => 1.0,
                    "seconds" => 1000.0,
                    _ => 60_000.0,
                };
                return (long)Math.Ceiling((double)amount * scale);
            }
        }

        return null;
    }

    /// <summary>Reads optional <c>duration_ms</c>/<c>duration_seconds</c>/<c>duration_minutes</c> from a JSON object.</summary>
    public static long? ReadDurationMs(JsonElement obj)
    {
        if (obj.TryGetProperty("duration_ms", out JsonElement ms) && ms.ValueKind == JsonValueKind.Number)
        {
            return (long)Math.Ceiling(ms.GetDouble());
        }

        if (obj.TryGetProperty("duration_seconds", out JsonElement sec) && sec.ValueKind == JsonValueKind.Number)
        {
            return (long)Math.Ceiling(sec.GetDouble() * 1000.0);
        }

        if (obj.TryGetProperty("duration_minutes", out JsonElement min) && min.ValueKind == JsonValueKind.Number)
        {
            return (long)Math.Ceiling(min.GetDouble() * 60_000.0);
        }

        return null;
    }

    /// <summary>Returns the optional condition-owned illumination radius on <paramref name="condition"/>.</summary>
    public static double? LightRadiusOf(Definition condition) =>
        condition.Json.TryGetProperty("light_radius", out JsonElement el) && el.ValueKind == JsonValueKind.Number
            ? el.GetDouble()
            : null;

    /// <summary>Reads all periodic emissions declared on <paramref name="condition"/>.</summary>
    public static List<ConditionEmitSpec> EmitsOf(Definition condition)
    {
        List<ConditionEmitSpec> result = [];
        if (!condition.Json.TryGetProperty("emit", out JsonElement emitEl))
        {
            return result;
        }

        if (emitEl.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement item in emitEl.EnumerateArray())
            {
                if (TryParseEmit(item, $"$.emit[{idx}].when", out ConditionEmitSpec? spec))
                {
                    result.Add(spec!);
                }

                idx++;
            }
        }
        else if (emitEl.ValueKind == JsonValueKind.Object && TryParseEmit(emitEl, "$.emit.when", out ConditionEmitSpec? single))
        {
            result.Add(single!);
        }

        return result;
    }

    private static bool TryParseEmit(JsonElement el, string whenPath, out ConditionEmitSpec? spec)
    {
        spec = null;
        if (el.ValueKind != JsonValueKind.Object
            || !el.TryGetProperty("stimulus", out JsonElement sEl) || sEl.ValueKind != JsonValueKind.String
            || !el.TryGetProperty("amount", out JsonElement aEl) || aEl.ValueKind != JsonValueKind.Number
            || !el.TryGetProperty("to", out JsonElement tEl) || tEl.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        double? radius = el.TryGetProperty("radius", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.Number
            ? rEl.GetDouble()
            : null;
        string? respect = el.TryGetProperty("respect", out JsonElement respEl) && respEl.ValueKind == JsonValueKind.String
            ? respEl.GetString()
            : null;
        string? resolvedWhen = el.TryGetProperty("when", out _) ? whenPath : null;
        spec = new ConditionEmitSpec(sEl.GetString()!, aEl.GetDecimal(), tEl.GetString()!, radius, respect, resolvedWhen);
        return true;
    }

    /// <summary>Reads all stimulus-driven <c>ends</c> transitions declared on <paramref name="condition"/>.</summary>
    public static List<ConditionEndSpec> EndsOf(Definition condition)
    {
        List<ConditionEndSpec> result = [];
        if (!condition.Json.TryGetProperty("ends", out JsonElement endsEl) || endsEl.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (JsonElement item in endsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("on", out JsonElement onEl) || onEl.ValueKind != JsonValueKind.String
                || !item.TryGetProperty("at_least", out JsonElement atEl) || atEl.ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            string? becomes = item.TryGetProperty("becomes", out JsonElement bEl) && bEl.ValueKind == JsonValueKind.String ? bEl.GetString() : null;
            string? transformTo = item.TryGetProperty("transform_to", out JsonElement trEl) && trEl.ValueKind == JsonValueKind.String ? trEl.GetString() : null;
            string? text = item.TryGetProperty("text", out JsonElement txEl) && txEl.ValueKind == JsonValueKind.String ? txEl.GetString() : null;
            result.Add(new ConditionEndSpec(onEl.GetString()!, atEl.GetDecimal(), becomes, transformTo, text));
        }

        return result;
    }

    /// <summary>Reads the optional <c>map_glyph</c> single character declared on <paramref name="condition"/>.</summary>
    public static char? MapGlyphOf(Definition condition)
    {
        if (condition.Json.TryGetProperty("map_glyph", out JsonElement glyphEl)
            && glyphEl.ValueKind == JsonValueKind.String
            && glyphEl.GetString() is { Length: 1 } text
            && !char.IsControl(text[0])
            && !char.IsWhiteSpace(text[0]))
        {
            return text[0];
        }

        return null;
    }

    /// <summary>Reads the optional <c>map_priority</c> integer declared on <paramref name="condition"/> (defaults to 0).</summary>
    public static int MapPriorityOf(Definition condition)
    {
        return condition.Json.TryGetProperty("map_priority", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Number
            ? pEl.GetInt32()
            : 0;
    }

    /// <summary>Reads the optional <c>on_expire</c> transition on <paramref name="condition"/>.</summary>
    public static ConditionExpireSpec? OnExpireOf(Definition condition)
    {
        if (!condition.Json.TryGetProperty("on_expire", out JsonElement exEl) || exEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? becomes = exEl.TryGetProperty("becomes", out JsonElement bEl) && bEl.ValueKind == JsonValueKind.String ? bEl.GetString() : null;
        string? transformTo = exEl.TryGetProperty("transform_to", out JsonElement trEl) && trEl.ValueKind == JsonValueKind.String ? trEl.GetString() : null;
        string? text = exEl.TryGetProperty("text", out JsonElement txEl) && txEl.ValueKind == JsonValueKind.String ? txEl.GetString() : null;
        return new ConditionExpireSpec(becomes, transformTo, text);
    }

    /// <summary>Reads all <c>catches</c> entries declared on a <c>material</c> definition.</summary>
    public static List<MaterialCatchSpec> CatchesOf(Definition material)
    {
        List<MaterialCatchSpec> result = [];
        if (!material.Json.TryGetProperty("catches", out JsonElement catchesEl) || catchesEl.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        int idx = 0;
        foreach (JsonElement item in catchesEl.EnumerateArray())
        {
            int curIdx = idx++;
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("on", out JsonElement onEl) || onEl.ValueKind != JsonValueKind.String
                || !item.TryGetProperty("at_least", out JsonElement atEl) || atEl.ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            string? becomes = item.TryGetProperty("becomes", out JsonElement bEl) && bEl.ValueKind == JsonValueKind.String ? bEl.GetString() : null;
            long? durMs = ReadDurationMs(item);
            Dictionary<string, decimal>? vals = null;
            if (item.TryGetProperty("values", out JsonElement valsEl) && valsEl.ValueKind == JsonValueKind.Object)
            {
                vals = new Dictionary<string, decimal>(StringComparer.Ordinal);
                foreach (JsonProperty p in valsEl.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.Number)
                    {
                        vals[p.Name] = p.Value.GetDecimal();
                    }
                }
            }

            string? accCond = item.TryGetProperty("accumulate", out JsonElement accEl) && accEl.ValueKind == JsonValueKind.String ? accEl.GetString() : null;
            string accKey = item.TryGetProperty("value", out JsonElement vkEl) && vkEl.ValueKind == JsonValueKind.String ? vkEl.GetString()! : "progress";
            decimal? accBy = item.TryGetProperty("by", out JsonElement byEl) && byEl.ValueKind == JsonValueKind.Number ? byEl.GetDecimal() : null;
            decimal? accAt = item.TryGetProperty("at", out JsonElement threshEl) && threshEl.ValueKind == JsonValueKind.Number ? threshEl.GetDecimal() : null;
            string? accBecomes = item.TryGetProperty("becomes_condition", out JsonElement abEl) && abEl.ValueKind == JsonValueKind.String ? abEl.GetString() : null;
            string? transformTo = item.TryGetProperty("transform_to", out JsonElement trEl) && trEl.ValueKind == JsonValueKind.String ? trEl.GetString() : null;
            string? text = item.TryGetProperty("text", out JsonElement txEl) && txEl.ValueKind == JsonValueKind.String ? txEl.GetString() : null;
            string? whenPath = item.TryGetProperty("when", out JsonElement whEl) && whEl.ValueKind == JsonValueKind.String
                ? $"$.catches[{curIdx}].when"
                : null;
            result.Add(new MaterialCatchSpec(
                onEl.GetString()!,
                atEl.GetDecimal(),
                becomes,
                durMs,
                vals,
                accCond,
                accKey,
                accBy,
                accAt,
                accBecomes,
                transformTo,
                text,
                whenPath));
        }

        return result;
    }

    /// <summary>Returns the canonical lowercase verbs handled by an <c>interaction</c> definition.</summary>
    public static List<string> VerbsOf(Definition interaction)
    {
        List<string> verbs = [];
        if (interaction.Json.TryGetProperty("verb", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.String)
        {
            verbs.Add(vEl.GetString()!.Trim().ToLowerInvariant());
        }

        if (interaction.Json.TryGetProperty("verbs", out JsonElement vsEl) && vsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in vsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    string v = item.GetString()!.Trim().ToLowerInvariant();
                    if (v.Length > 0 && !verbs.Contains(v, StringComparer.OrdinalIgnoreCase))
                    {
                        verbs.Add(v);
                    }
                }
            }
        }

        return verbs;
    }

    /// <summary>Returns all aliases declared on an <c>interaction</c> definition.</summary>
    public static List<string> AliasesOf(Definition interaction)
    {
        List<string> aliases = [];
        if (interaction.Json.TryGetProperty("aliases", out JsonElement alEl) && alEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in alEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    string a = item.GetString()!.Trim().ToLowerInvariant();
                    if (a.Length > 0)
                    {
                        aliases.Add(a);
                    }
                }
            }
        }

        return aliases;
    }

    /// <summary>Reads the explicit <c>overrides</c> target IDs declared on a <c>material</c> or <c>interaction</c> definition.</summary>
    public static List<string> OverridesOf(Definition definition)
    {
        List<string> list = [];
        if (definition.Json.TryGetProperty("overrides", out JsonElement ovEl) && ovEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in ovEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    list.Add(item.GetString()!);
                }
            }
        }

        return list;
    }

    /// <summary>Extracts static <c>tags</c> from any JSON object carrying a <c>"tags"</c> string array.</summary>
    public static HashSet<string> ReadTags(JsonElement json)
    {
        HashSet<string> tags = new(StringComparer.OrdinalIgnoreCase);
        if (json.TryGetProperty("tags", out JsonElement tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement el in tagsEl.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString()))
                {
                    tags.Add(el.GetString()!.Trim());
                }
            }
        }

        return tags;
    }
}
