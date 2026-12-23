using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jint;
using Jint.Native;
using Jint.Native.Array;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Descriptors;
using RustyTales.Kernel.Modules;

namespace RustyTales.Kernel.Scripts;

/// <summary>Primitive scalar kinds supported by <see cref="ScriptSchemaType"/>.</summary>
public enum ScriptPrimitive
{
    Number,
    Boolean,
    String,
}

/// <summary>One named field of a <see cref="ScriptRecordType"/>.</summary>
public sealed record ScriptRecordField(string Name, ScriptSchemaType Type);

/// <summary>
/// A compact, JSON-authorable type schema shared across <c>scripts.state</c>,
/// <c>"type": "data"</c> definitions, <c>scripts.exports</c>, and future
/// script-facing configs. Validates JSON and JS values identically and emits
/// exact TypeScript declarations.
/// </summary>
public abstract record ScriptSchemaType(bool Nullable = false)
{
    public abstract string Describe();

    public abstract string ToTypeScript(bool optionalNullableFields = false);

    public abstract void WriteSchemaJson(Utf8JsonWriter writer);

    public JsonElement ToSchemaJson()
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer, ScriptSchema.JsonWriterOptions))
        {
            WriteSchemaJson(writer);
        }

        using JsonDocument doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }

    internal static string QuoteTsString(string text) => JsonSerializer.Serialize(text);
}

public sealed record ScriptPrimitiveType(ScriptPrimitive Kind, bool Nullable = false) : ScriptSchemaType(Nullable)
{
    public static ScriptPrimitiveType Number { get; } = new(ScriptPrimitive.Number);
    public static ScriptPrimitiveType Boolean { get; } = new(ScriptPrimitive.Boolean);
    public static ScriptPrimitiveType String { get; } = new(ScriptPrimitive.String);

    public string Name => Kind switch
    {
        ScriptPrimitive.Number => "number",
        ScriptPrimitive.Boolean => "boolean",
        _ => "string",
    };

    public override string Describe() => Nullable ? $"{Name}?" : Name;

    public override string ToTypeScript(bool optionalNullableFields = false) =>
        Nullable ? $"{Name} | null" : Name;

    public override void WriteSchemaJson(Utf8JsonWriter writer) => writer.WriteStringValue(Describe());
}

public sealed record ScriptEnumType(IReadOnlyList<string> Values, bool Nullable = false) : ScriptSchemaType(Nullable)
{
    public override string Describe()
    {
        string body = string.Join(" | ", Values.Select(QuoteTsString));
        return Nullable ? $"({body}) | null" : body;
    }

    public override string ToTypeScript(bool optionalNullableFields = false)
    {
        string body = string.Join(" | ", Values.Select(QuoteTsString));
        return Nullable ? $"{body} | null" : body;
    }

    public override void WriteSchemaJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteStartArray("enum");
        foreach (string value in Values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
        if (Nullable)
        {
            writer.WriteBoolean("nullable", true);
        }

        writer.WriteEndObject();
    }
}

public sealed record ScriptListType(ScriptSchemaType Item, bool Nullable = false) : ScriptSchemaType(Nullable)
{
    public override string Describe() => Nullable ? $"list<{Item.Describe()}>?" : $"list<{Item.Describe()}>";

    public override string ToTypeScript(bool optionalNullableFields = false)
    {
        string inner = Item.ToTypeScript(optionalNullableFields);
        string array = Item is ScriptPrimitiveType { Nullable: false } ? $"readonly {inner}[]" : $"readonly ({inner})[]";
        return Nullable ? $"{array} | null" : array;
    }

    public override void WriteSchemaJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("list");
        Item.WriteSchemaJson(writer);
        if (Nullable)
        {
            writer.WriteBoolean("nullable", true);
        }

        writer.WriteEndObject();
    }
}

public sealed record ScriptMapType(ScriptSchemaType Value, bool Nullable = false) : ScriptSchemaType(Nullable)
{
    public override string Describe() => Nullable ? $"map<{Value.Describe()}>?" : $"map<{Value.Describe()}>";

    public override string ToTypeScript(bool optionalNullableFields = false)
    {
        string valueType = Value.ToTypeScript(optionalNullableFields);
        string map = optionalNullableFields
            ? $"Readonly<Record<string, {valueType} | undefined>>"
            : $"Readonly<Record<string, {valueType}>>";
        return Nullable ? $"{map} | null" : map;
    }

    public override void WriteSchemaJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("map");
        Value.WriteSchemaJson(writer);
        if (Nullable)
        {
            writer.WriteBoolean("nullable", true);
        }

        writer.WriteEndObject();
    }
}

public sealed record ScriptRecordType(IReadOnlyList<ScriptRecordField> Fields, bool Nullable = false, bool Open = false) : ScriptSchemaType(Nullable)
{
    public static ScriptRecordType Empty { get; } = new([]);

    /// <summary>The value of a record with no fields.</summary>
    public static JsonElement EmptyValue { get; } = JsonDocument.Parse("{}").RootElement;

    public override string Describe()
    {
        string body = Fields.Count == 0
            ? (Open ? "{ ... }" : "{}")
            : "{ " + string.Join(", ", Fields.Select(field => $"{field.Name}: {field.Type.Describe()}")) + (Open ? ", ..." : "") + " }";
        return Nullable ? $"{body}?" : body;
    }

    public override string ToTypeScript(bool optionalNullableFields = false)
    {
        string body = Fields.Count == 0
            ? (Open ? "{ readonly [key: string]: ScriptJsonValue | undefined; }" : "Record<string, never>")
            : "{ " + string.Concat(Fields.Select(field =>
                $"readonly {field.Name}{(optionalNullableFields && field.Type.Nullable ? "?" : "")}: {field.Type.ToTypeScript(optionalNullableFields)}; "))
              + (Open ? "readonly [key: string]: ScriptJsonValue | undefined; " : "")
              + "}";
        return Nullable ? $"{body} | null" : body;
    }

    public override void WriteSchemaJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteStartObject("record");
        foreach (ScriptRecordField field in Fields)
        {
            writer.WritePropertyName(field.Name);
            field.Type.WriteSchemaJson(writer);
        }

        writer.WriteEndObject();
        if (Open)
        {
            writer.WriteBoolean("open", true);
        }

        if (Nullable)
        {
            writer.WriteBoolean("nullable", true);
        }

        writer.WriteEndObject();
    }
}

/// <summary>Any deterministic JSON-compatible script value (scalar, null, array, or plain object).</summary>
public sealed record ScriptAnyJsonType(bool Nullable = false) : ScriptSchemaType(Nullable)
{
    public static ScriptAnyJsonType Any { get; } = new(Nullable: false);

    public static ScriptAnyJsonType Optional { get; } = new(Nullable: true);

    public override string Describe() => Nullable ? "json?" : "json";

    public override string ToTypeScript(bool optionalNullableFields = false) => "ScriptJsonValue";

    public override void WriteSchemaJson(Utf8JsonWriter writer) => writer.WriteStringValue(Describe());
}

/// <summary>A value matching one of several schema shapes (for example a string shorthand or a structured record, or a list or map).</summary>
public sealed record ScriptUnionType(IReadOnlyList<ScriptSchemaType> Options, bool Nullable = false) : ScriptSchemaType(Nullable)
{
    /// <summary>Any scalar value: number, boolean, or string.</summary>
    public static ScriptUnionType Scalar { get; } = new([ScriptPrimitiveType.Number, ScriptPrimitiveType.Boolean, ScriptPrimitiveType.String]);

    /// <summary>Any scalar value or null (used in patch maps where null clears a key).</summary>
    public static ScriptUnionType NullableScalar { get; } = new([ScriptPrimitiveType.Number, ScriptPrimitiveType.Boolean, ScriptPrimitiveType.String], Nullable: true);

    public override string Describe()
    {
        string body = string.Join(" | ", Options.Select(option => option.Describe()));
        return Nullable ? $"({body}) | null" : body;
    }

    public override string ToTypeScript(bool optionalNullableFields = false)
    {
        string body = string.Join(" | ", Options.Select(option => option.ToTypeScript(optionalNullableFields)));
        return Nullable ? $"{body} | null" : body;
    }

    public override void WriteSchemaJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteStartArray("union");
        foreach (ScriptSchemaType option in Options)
        {
            option.WriteSchemaJson(writer);
        }

        writer.WriteEndArray();
        if (Nullable)
        {
            writer.WriteBoolean("nullable", true);
        }

        writer.WriteEndObject();
    }
}

/// <summary>A record selected by a string tag. Each variant includes its literal tag field.</summary>
public sealed record ScriptTaggedType(string Tag, IReadOnlyDictionary<string, ScriptRecordType> Variants, bool Nullable = false) : ScriptSchemaType(Nullable)
{
    public override string Describe() => ToTypeScript();

    public override string ToTypeScript(bool optionalNullableFields = false)
    {
        string union = string.Join(" | ", Variants.Values.Select(value => value.ToTypeScript(optionalNullableFields)));
        return Nullable ? $"{union} | null" : union;
    }

    public override void WriteSchemaJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteStartObject("tagged");
        writer.WriteString("tag", Tag);
        writer.WriteStartObject("variants");
        foreach ((string name, ScriptRecordType variant) in Variants)
        {
            writer.WriteStartObject(name);
            foreach (ScriptRecordField field in variant.Fields.Where(field => field.Name != Tag))
            {
                writer.WritePropertyName(field.Name);
                field.Type.WriteSchemaJson(writer);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
        if (Nullable)
        {
            writer.WriteBoolean("nullable", true);
        }

        writer.WriteEndObject();
    }
}

/// <summary>
/// Parses <see cref="ScriptSchemaType"/> definitions from JSON and validates or
/// normalizes both JSON and Jint values deterministically (6-decimal rounding,
/// depth and node bounds, deep-frozen JS views).
/// </summary>
public static class ScriptSchema
{
    public const int MaxDepth = 32;

    /// <summary>The most values one structured value may hold: enough for a group of several hundred people with twenty fields each.</summary>
    public const int MaxNodes = 65_536;

    public const string FormatDescription =
        "\"number\", \"boolean\", \"string\" (optionally suffixed with \"?\" for nullable or \"[]\" for lists), " +
        "or an object { \"list\": <type> }, { \"map\": <type> }, { \"record\": { \"<field>\": <type> } }, { \"enum\": [\"a\", ...] }, { \"ref\": \"<local schema>\" }, or { \"tagged\": { \"tag\": \"kind\", \"variants\": { \"<tag>\": { \"<field>\": <type> } } } } (each with optional \"nullable\": true)";

    internal static readonly JsonWriterOptions JsonWriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Parses a schema expression from JSON, reporting located errors to <paramref name="error"/>.</summary>
    public static ScriptSchemaType? Parse(JsonElement element, string path, Action<string, string, string> error, string rule = "schema.type", IReadOnlyDictionary<string, ScriptSchemaType>? declarations = null)
    {
        return ParseNode(element, path, depth: 0, error, rule, Lookup(declarations, error, rule));
    }

    /// <summary>Parses an object of <c>{ "&lt;field&gt;": &lt;type&gt; }</c> into a <see cref="ScriptRecordType"/>.</summary>
    public static ScriptRecordType? ParseFieldMap(JsonElement element, string path, Action<string, string, string> error, string rule = "schema.type", IReadOnlyDictionary<string, ScriptSchemaType>? declarations = null)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            error(rule, path, $"Expected an object mapping field names to schema types ({FormatDescription}), but this is {JsonFiles.Describe(element.ValueKind)}.");
            return null;
        }

        return ParseRecordFields(element, path, depth: 0, nullable: false, error, rule, Lookup(declarations, error, rule));
    }

    private static Func<string, string, ScriptSchemaType?> Lookup(IReadOnlyDictionary<string, ScriptSchemaType>? declarations, Action<string, string, string> error, string rule) =>
        (name, path) => declarations is not null && declarations.TryGetValue(name, out ScriptSchemaType? type)
            ? type
            : FailNull(error, rule, path, $"Unknown local schema '{name}'. Declare it in module.json's schemas.");

    /// <summary>Reads module-owned shapes, resolving forward references and reporting cycles at the reference.</summary>
    public static IReadOnlyDictionary<string, ScriptSchemaType> ParseDeclarations(JsonElement element, string path, Action<string, string, string> error, string rule = "manifest.schemas")
    {
        Dictionary<string, ScriptSchemaType> parsed = new(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object)
        {
            error(rule, path, "Schemas must be an object mapping local names to schema types.");
            return parsed;
        }

        Dictionary<string, JsonElement> raw = new(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            string at = $"{path}.{property.Name}";
            if (property.Name.Length == 0 || !char.IsAsciiLetter(property.Name[0])
                || !property.Name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                error(rule, at, "A schema name starts with a letter and contains only letters, digits and underscores.");
            }
            else if (!raw.TryAdd(property.Name, property.Value))
            {
                error(rule, at, $"Schema '{property.Name}' is declared twice.");
            }
        }

        HashSet<string> visiting = new(StringComparer.Ordinal);
        HashSet<string> failed = new(StringComparer.Ordinal);
        ScriptSchemaType? Resolve(string name, string at)
        {
            if (parsed.TryGetValue(name, out ScriptSchemaType? found))
            {
                return found;
            }

            if (!raw.TryGetValue(name, out JsonElement schema))
            {
                return FailNull(error, rule, at, $"Unknown local schema '{name}'. Declare it in module.json's schemas.");
            }

            if (failed.Contains(name))
            {
                return null;
            }

            if (!visiting.Add(name))
            {
                return FailNull(error, rule, at, $"Schema '{name}' has a circular reference.");
            }

            ScriptSchemaType? result = ParseNode(schema, $"{path}.{name}", 0, error, rule, Resolve);
            visiting.Remove(name);
            if (result is null)
            {
                failed.Add(name);
            }
            else
            {
                parsed.Add(name, result);
            }

            return result;
        }

        foreach (string name in raw.Keys)
        {
            Resolve(name, $"{path}.{name}");
        }

        return parsed;
    }

    /// <summary>Infers the primitive schema type of a scalar JSON value (<c>number</c>, <c>boolean</c>, or <c>string</c>).</summary>
    public static ScriptPrimitiveType? InferScalar(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Number => ScriptPrimitiveType.Number,
        JsonValueKind.True or JsonValueKind.False => ScriptPrimitiveType.Boolean,
        JsonValueKind.String => ScriptPrimitiveType.String,
        _ => null,
    };

    /// <summary>
    /// Validates and normalizes <paramref name="value"/> against <paramref name="type"/>:
    /// checks types, rounds numbers to 6 decimal places, fills omitted nullable record fields
    /// with <c>null</c>, and enforces <see cref="MaxDepth"/> and <see cref="MaxNodes"/>.
    /// Returns a cloned normalized <see cref="JsonElement"/>, or null if any error was reported.
    /// </summary>
    public static JsonElement? NormalizeJson(JsonElement value, ScriptSchemaType type, string path, Action<string, string> error)
    {
        bool failed = false;
        void Report(string at, string message)
        {
            failed = true;
            error(at, message);
        }

        int nodes = 0;
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer, JsonWriterOptions))
        {
            WriteValidatedJson(writer, value, type, path, depth: 0, ref nodes, Report);
        }

        if (failed)
        {
            return null;
        }

        using JsonDocument doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Validates and normalizes arbitrary JSON (such as a definition's <c>meta</c> bag or
    /// schema-less save data): checks finite numbers (rounded to 6 decimal places),
    /// <see cref="MaxDepth"/>, and <see cref="MaxNodes"/>.
    /// </summary>
    public static JsonElement? NormalizeUntypedJson(JsonElement value, string path, Action<string, string> error)
    {
        bool failed = false;
        void Report(string at, string message)
        {
            failed = true;
            error(at, message);
        }

        int nodes = 0;
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer, JsonWriterOptions))
        {
            WriteUntypedJson(writer, value, path, depth: 0, ref nodes, Report);
        }

        if (failed)
        {
            return null;
        }

        using JsonDocument doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Converts and validates a Jint <see cref="JsValue"/> against <paramref name="type"/>
    /// into a deterministic cloned <see cref="JsonElement"/>. Throws <see cref="ScriptValueException"/>
    /// on any type mismatch, non-finite number, cycle, or depth/node bound violation.
    /// When <paramref name="omitUndefined"/> is true, omitted (<c>undefined</c>) nullable fields on
    /// records are left out of the resulting JSON instead of written as <c>null</c>, preserving the
    /// difference between "leave unchanged" and an explicit <c>null</c> patch.
    /// </summary>
    public static JsonElement FromScript(JsValue value, ScriptSchemaType type, string path, bool omitUndefined = false)
    {
        HashSet<ObjectInstance> visiting = new(ReferenceEqualityComparer.Instance);
        int nodes = 0;
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer, JsonWriterOptions))
        {
            WriteValidatedScript(writer, value, type, path, visiting, depth: 0, ref nodes, omitUndefined);
        }

        using JsonDocument doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Converts an arbitrary Jint <see cref="JsValue"/> into a deterministic cloned
    /// <see cref="JsonElement"/> (6-decimal rounding, finite numbers, cycle rejection,
    /// <see cref="MaxDepth"/> and <see cref="MaxNodes"/> bounds). Throws
    /// <see cref="ScriptValueException"/> on functions, symbols, cycles, or out-of-range numbers.
    /// </summary>
    public static JsonElement FromScriptUntyped(JsValue value, string path)
    {
        HashSet<ObjectInstance> visiting = new(ReferenceEqualityComparer.Instance);
        int nodes = 0;
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer, JsonWriterOptions))
        {
            WriteUntypedScript(writer, value, path, visiting, depth: 0, ref nodes);
        }

        using JsonDocument doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }

    private static void WriteUntypedScript(Utf8JsonWriter writer, JsValue value, string path, HashSet<ObjectInstance> visiting, int depth, ref int nodes)
    {
        if (++nodes > MaxNodes)
        {
            throw new ScriptValueException($"{path} exceeds the structured script limit ({MaxNodes} values)");
        }

        if (value.IsNull())
        {
            writer.WriteNullValue();
        }
        else if (value.IsBoolean())
        {
            writer.WriteBooleanValue(value.AsBoolean());
        }
        else if (value.IsString())
        {
            writer.WriteStringValue(value.AsString());
        }
        else if (value.IsNumber())
        {
            writer.WriteNumberValue(ScriptValues.Number(value.AsNumber(), path));
        }
        else if (value.IsArray())
        {
            if (depth >= MaxDepth)
            {
                throw new ScriptValueException($"{path} is nested deeper than {MaxDepth} levels");
            }

            ArrayInstance array = value.AsArray();
            if (!visiting.Add(array))
            {
                throw new ScriptValueException($"{path} contains a circular reference");
            }

            try
            {
                double rawLength = array.Get("length").AsNumber();
                if (!double.IsFinite(rawLength) || rawLength < 0 || rawLength > MaxNodes || nodes + (long)rawLength > MaxNodes)
                {
                    throw new ScriptValueException($"{path} array length ({rawLength}) exceeds the structured script limit ({MaxNodes} values)");
                }

                uint length = (uint)rawLength;
                writer.WriteStartArray();
                for (uint index = 0; index < length; index++)
                {
                    JsValue item = array.Get(index.ToString(CultureInfo.InvariantCulture));
                    WriteUntypedScript(writer, item.IsUndefined() ? JsValue.Null : item, $"{path}[{index}]", visiting, depth + 1, ref nodes);
                }

                writer.WriteEndArray();
            }
            finally
            {
                visiting.Remove(array);
            }
        }
        else if (IsPlainObject(value))
        {
            if (depth >= MaxDepth)
            {
                throw new ScriptValueException($"{path} is nested deeper than {MaxDepth} levels");
            }

            ObjectInstance obj = value.AsObject();
            if (!visiting.Add(obj))
            {
                throw new ScriptValueException($"{path} contains a circular reference");
            }

            try
            {
                List<string> keys = [];
                foreach (JsValue key in obj.GetOwnPropertyKeys(Types.String))
                {
                    if (obj.GetOwnProperty(key).Enumerable)
                    {
                        keys.Add(key.AsString());
                    }
                }

                keys.Sort(StringComparer.Ordinal);
                writer.WriteStartObject();
                foreach (string key in keys)
                {
                    JsValue field = obj.Get(key);
                    if (!field.IsUndefined())
                    {
                        writer.WritePropertyName(key);
                        WriteUntypedScript(writer, field, $"{path}.{key}", visiting, depth + 1, ref nodes);
                    }
                }

                writer.WriteEndObject();
            }
            finally
            {
                visiting.Remove(obj);
            }
        }
        else
        {
            throw new ScriptValueException($"{path} must be a number, boolean, text, null, array or plain object, but the script gave {DescribeScript(value)}");
        }
    }

    /// <summary>Converts a <see cref="JsonElement"/> into a deep-frozen Jint value safe for read-only script access.</summary>
    public static JsValue ToScript(Engine engine, JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => JsValue.Null,
            JsonValueKind.True => JsBoolean.True,
            JsonValueKind.False => JsBoolean.False,
            JsonValueKind.String => new JsString(element.GetString()!),
            JsonValueKind.Number => element.TryGetDecimal(out decimal dec)
                ? JsNumber.Create((double)dec)
                : JsNumber.Create(element.GetDouble()),
            JsonValueKind.Array => ToScriptArray(engine, element),
            JsonValueKind.Object => ToScriptObject(engine, element),
            _ => JsValue.Null,
        };
    }

    /// <summary>Converts a <see cref="JsonElement"/> into a <see cref="JsonNode"/> tree for projection slices.</summary>
    public static JsonNode? ToJsonNode(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.True => JsonValue.Create(true),
            JsonValueKind.False => JsonValue.Create(false),
            JsonValueKind.String => JsonValue.Create(element.GetString()!),
            JsonValueKind.Number => element.TryGetDecimal(out decimal dec)
                ? JsonValue.Create(dec)
                : JsonValue.Create(element.GetDouble()),
            JsonValueKind.Array => ToJsonArrayNode(element),
            JsonValueKind.Object => ToJsonObjectNode(element),
            _ => null,
        };
    }

    /// <summary>
    /// Formats a normalized JSON value for facts and transcripts: plain scalars match
    /// <see cref="Expressions.Value.ToString"/> (unquoted strings, canonical numbers),
    /// while null, arrays and objects format as compact JSON.
    /// </summary>
    public static string FormatValue(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString()!,
            JsonValueKind.Number when element.TryGetDecimal(out decimal dec) => dec.ToString("0.############", CultureInfo.InvariantCulture),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => "null",
            _ => element.GetRawText(),
        };
    }

    /// <summary>Creates a cloned <see cref="JsonElement"/> from a scalar expression <see cref="Expressions.Value"/>.</summary>
    public static JsonElement FromScalar(Expressions.Value value)
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer, JsonWriterOptions))
        {
            switch (value.Type)
            {
                case Expressions.ExprType.Number:
                    writer.WriteNumberValue(Math.Round(value.Number, ScriptValues.Decimals, MidpointRounding.ToEven));
                    break;
                case Expressions.ExprType.Boolean:
                    writer.WriteBooleanValue(value.Boolean);
                    break;
                default:
                    writer.WriteStringValue(value.Text);
                    break;
            }
        }

        using JsonDocument doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }

    /// <summary>Converts a scalar <see cref="JsonElement"/> into an expression <see cref="Expressions.Value"/>, or null for null/array/object.</summary>
    public static Expressions.Value? TryToScalar(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Number when element.TryGetDecimal(out decimal dec) => Expressions.Value.Of(dec),
        JsonValueKind.True => Expressions.Value.Of(true),
        JsonValueKind.False => Expressions.Value.Of(false),
        JsonValueKind.String => Expressions.Value.Of(element.GetString()!),
        _ => null,
    };

    /// <summary>Creates a cloned <see cref="JsonElement"/> representing a JSON <c>null</c>.</summary>
    public static JsonElement NullElement { get; } = CreateStaticElement("null");

    /// <summary>Creates a cloned <see cref="JsonElement"/> representing an empty JSON object <c>{}</c>.</summary>
    public static JsonElement EmptyObjectElement { get; } = CreateStaticElement("{}");

    private static JsonElement CreateStaticElement(string rawJson)
    {
        using JsonDocument doc = JsonDocument.Parse(rawJson);
        return doc.RootElement.Clone();
    }

    private static ScriptSchemaType? ParseNode(JsonElement element, string path, int depth, Action<string, string, string> error, string rule, Func<string, string, ScriptSchemaType?> resolve)
    {
        if (depth >= MaxDepth)
        {
            error(rule, path, $"Schema is nested deeper than {MaxDepth} levels.");
            return null;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            return ParseStringShorthand(element.GetString()!, path, depth, error, rule);
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            error(rule, path, $"Expected a schema type ({FormatDescription}), but this is {JsonFiles.Describe(element.ValueKind)}.");
            return null;
        }

        bool nullable = false;
        string? shapeKey = null;
        JsonElement shapeValue = default;
        bool invalid = false;

        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (property.Name == "nullable")
            {
                if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    nullable = property.Value.GetBoolean();
                }
                else
                {
                    error(rule, $"{path}.nullable", $"\"nullable\" must be true or false, but this is {JsonFiles.Describe(property.Value.ValueKind)}.");
                    invalid = true;
                }

                continue;
            }

            if (property.Name is "list" or "map" or "record" or "enum" or "ref" or "tagged")
            {
                if (shapeKey is not null)
                {
                    error(rule, path, $"A schema object must declare one shape (found both \"{shapeKey}\" and \"{property.Name}\").");
                    invalid = true;
                }
                else
                {
                    shapeKey = property.Name;
                    shapeValue = property.Value;
                }

                continue;
            }

            error(rule, $"{path}.{property.Name}", $"'{property.Name}' is not a schema keyword. Allowed keywords: list, map, record, enum, ref, tagged, nullable.");
            invalid = true;
        }

        if (shapeKey is null)
        {
            error(rule, path, $"A schema object must declare one shape. Expected {FormatDescription}.");
            return null;
        }

        if (invalid)
        {
            return null;
        }

        switch (shapeKey)
        {
            case "list":
                ScriptSchemaType? item = ParseNode(shapeValue, $"{path}.list", depth + 1, error, rule, resolve);
                return item is null ? null : new ScriptListType(item, nullable);

            case "map":
                ScriptSchemaType? valueType = ParseNode(shapeValue, $"{path}.map", depth + 1, error, rule, resolve);
                return valueType is null ? null : new ScriptMapType(valueType, nullable);

            case "record":
                if (shapeValue.ValueKind != JsonValueKind.Object)
                {
                    error(rule, $"{path}.record", $"\"record\" must be an object mapping field names to schema types, but this is {JsonFiles.Describe(shapeValue.ValueKind)}.");
                    return null;
                }

                return ParseRecordFields(shapeValue, $"{path}.record", depth + 1, nullable, error, rule, resolve);

            case "enum":
                return ParseEnum(shapeValue, $"{path}.enum", nullable, error, rule);

            case "ref":
                if (shapeValue.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(shapeValue.GetString()))
                {
                    return FailNull(error, rule, $"{path}.ref", "A schema reference names a local declaration, for example \"Person\".");
                }

                ScriptSchemaType? target = resolve(shapeValue.GetString()!, $"{path}.ref");
                return target is null || !nullable ? target : MakeNullable(target);

            case "tagged":
                return ParseTagged(shapeValue, $"{path}.tagged", depth + 1, nullable, error, rule, resolve);

            default:
                return null;
        }
    }

    private static ScriptSchemaType? ParseStringShorthand(string raw, string path, int depth, Action<string, string, string> error, string rule)
    {
        if (depth >= MaxDepth)
        {
            error(rule, path, $"Schema is nested deeper than {MaxDepth} levels.");
            return null;
        }

        if (string.IsNullOrEmpty(raw))
        {
            error(rule, path, $"Empty schema type. Expected {FormatDescription}.");
            return null;
        }

        bool nullable = false;
        string trimmed = raw;
        if (trimmed.EndsWith('?'))
        {
            nullable = true;
            trimmed = trimmed[..^1];
        }

        if (trimmed.EndsWith("[]", StringComparison.Ordinal))
        {
            string innerText = trimmed[..^2];
            ScriptSchemaType? inner = ParseStringShorthand(innerText, path, depth + 1, error, rule);
            return inner is null ? null : new ScriptListType(inner, nullable);
        }

        return trimmed switch
        {
            "number" => new ScriptPrimitiveType(ScriptPrimitive.Number, nullable),
            "boolean" => new ScriptPrimitiveType(ScriptPrimitive.Boolean, nullable),
            "string" => new ScriptPrimitiveType(ScriptPrimitive.String, nullable),
            _ => FailNull(error, rule, path, $"'{raw}' is not a schema type. Expected {FormatDescription}."),
        };
    }

    private static ScriptSchemaType MakeNullable(ScriptSchemaType type) => type switch
    {
        ScriptPrimitiveType primitive => primitive with { Nullable = true },
        ScriptEnumType enumeration => enumeration with { Nullable = true },
        ScriptListType list => list with { Nullable = true },
        ScriptMapType map => map with { Nullable = true },
        ScriptRecordType record => record with { Nullable = true },
        ScriptTaggedType tagged => tagged with { Nullable = true },
        ScriptAnyJsonType any => any with { Nullable = true },
        ScriptUnionType union => union with { Nullable = true },
        _ => throw new InvalidOperationException($"Unknown script schema type {type.GetType().Name}."),
    };

    private static ScriptTaggedType? ParseTagged(JsonElement value, string path, int depth, bool nullable, Action<string, string, string> error, string rule, Func<string, string, ScriptSchemaType?> resolve)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            error(rule, path, "A tagged schema needs an object with tag and variants.");
            return null;
        }

        bool failed = false;
        foreach (JsonProperty property in value.EnumerateObject())
        {
            if (property.Name is not ("tag" or "variants"))
            {
                error(rule, $"{path}.{property.Name}", "A tagged schema has only tag and variants.");
                failed = true;
            }
        }

        string? tag = value.TryGetProperty("tag", out JsonElement tagEl) && tagEl.ValueKind == JsonValueKind.String
            ? tagEl.GetString()
            : null;
        if (tag is null || !ModuleScripts.IsFieldName(tag))
        {
            error(rule, $"{path}.tag", "The tag must be a record field name: lowercase letters, digits and underscores, starting with a letter.");
            failed = true;
        }

        if (!value.TryGetProperty("variants", out JsonElement variantsEl) || variantsEl.ValueKind != JsonValueKind.Object || !variantsEl.EnumerateObject().Any())
        {
            error(rule, $"{path}.variants", "Variants must be a non-empty object mapping tag values to field maps.");
            return null;
        }

        Dictionary<string, ScriptRecordType> variants = new(StringComparer.Ordinal);
        foreach (JsonProperty variant in variantsEl.EnumerateObject())
        {
            string at = $"{path}.variants.{variant.Name}";
            if (string.IsNullOrEmpty(variant.Name) || variant.Value.ValueKind != JsonValueKind.Object)
            {
                error(rule, at, "Each variant needs a non-empty tag value and an object of fields.");
                failed = true;
                continue;
            }

            if (tag is not null && variant.Value.TryGetProperty(tag, out _))
            {
                error(rule, $"{at}.{tag}", "The tag field is supplied by the variant name; do not declare it again.");
                failed = true;
                continue;
            }

            ScriptRecordType? fields = ParseRecordFields(variant.Value, at, depth + 1, false, error, rule, resolve);
            if (fields is null || tag is null)
            {
                failed = true;
                continue;
            }

            ScriptRecordType record = new([new ScriptRecordField(tag, new ScriptEnumType([variant.Name])), .. fields.Fields]);
            if (!variants.TryAdd(variant.Name, record))
            {
                error(rule, at, $"Variant '{variant.Name}' is declared twice.");
                failed = true;
            }
        }

        return failed ? null : new ScriptTaggedType(tag!, variants, nullable);
    }

    private static ScriptRecordType? ParseRecordFields(JsonElement obj, string path, int depth, bool nullable, Action<string, string, string> error, string rule, Func<string, string, ScriptSchemaType?> resolve)
    {
        List<ScriptRecordField> fields = [];
        bool failed = false;
        foreach (JsonProperty property in obj.EnumerateObject())
        {
            string fieldPath = $"{path}.{property.Name}";
            if (!ModuleScripts.IsFieldName(property.Name))
            {
                error(rule, fieldPath, $"'{property.Name}' isn't a valid record field name: use a lowercase letter, then lowercase letters, digits and underscores.");
                failed = true;
                continue;
            }

            ScriptSchemaType? fieldType = ParseNode(property.Value, fieldPath, depth + 1, error, rule, resolve);
            if (fieldType is null)
            {
                failed = true;
            }
            else
            {
                fields.Add(new ScriptRecordField(property.Name, fieldType));
            }
        }

        return failed ? null : new ScriptRecordType(fields, nullable);
    }

    private static ScriptEnumType? ParseEnum(JsonElement array, string path, bool nullable, Action<string, string, string> error, string rule)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0)
        {
            error(rule, path, "\"enum\" must be a non-empty array of string literals, like [\"idle\", \"active\"].");
            return null;
        }

        List<string> values = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        bool failed = false;
        int index = 0;
        foreach (JsonElement item in array.EnumerateArray())
        {
            string itemPath = $"{path}[{index++}]";
            if (item.ValueKind != JsonValueKind.String)
            {
                error(rule, itemPath, $"Each enum value must be a string, but this is {JsonFiles.Describe(item.ValueKind)}.");
                failed = true;
                continue;
            }

            string text = item.GetString()!;
            if (!seen.Add(text))
            {
                error(rule, itemPath, $"Duplicate enum value \"{text}\".");
                failed = true;
                continue;
            }

            values.Add(text);
        }

        return failed ? null : new ScriptEnumType(values, nullable);
    }

    private static ScriptSchemaType? FailNull(Action<string, string, string> error, string rule, string path, string message)
    {
        error(rule, path, message);
        return null;
    }

    private static void WriteValidatedJson(Utf8JsonWriter writer, JsonElement value, ScriptSchemaType type, string path, int depth, ref int nodes, Action<string, string> error)
    {
        if (++nodes > MaxNodes)
        {
            error(path, $"Value exceeds the structured script limit ({MaxNodes} values).");
            writer.WriteNullValue();
            return;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            if (type.Nullable)
            {
                writer.WriteNullValue();
            }
            else
            {
                error(path, $"Expected {type.Describe()}, but this is null.");
                writer.WriteNullValue();
            }

            return;
        }

        switch (type)
        {
            case ScriptPrimitiveType { Kind: ScriptPrimitive.Number }:
                if (value.ValueKind != JsonValueKind.Number || !TryReadRoundedNumber(value, out decimal dec))
                {
                    error(path, $"Expected {type.Describe()}, but this is {DescribeJson(value)}.");
                    writer.WriteNumberValue(0);
                    return;
                }

                writer.WriteNumberValue(dec);
                return;

            case ScriptPrimitiveType { Kind: ScriptPrimitive.Boolean }:
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error(path, $"Expected {type.Describe()}, but this is {DescribeJson(value)}.");
                    writer.WriteBooleanValue(false);
                    return;
                }

                writer.WriteBooleanValue(value.GetBoolean());
                return;

            case ScriptPrimitiveType { Kind: ScriptPrimitive.String }:
                if (value.ValueKind != JsonValueKind.String)
                {
                    error(path, $"Expected {type.Describe()}, but this is {DescribeJson(value)}.");
                    writer.WriteStringValue("");
                    return;
                }

                writer.WriteStringValue(value.GetString()!);
                return;

            case ScriptEnumType enumType:
                if (value.ValueKind != JsonValueKind.String || !enumType.Values.Contains(value.GetString()!, StringComparer.Ordinal))
                {
                    error(path, $"Expected one of {enumType.Describe()}, but this is {DescribeJson(value)}.");
                    writer.WriteStringValue("");
                    return;
                }

                writer.WriteStringValue(value.GetString()!);
                return;

            case ScriptListType listType:
                if (value.ValueKind != JsonValueKind.Array)
                {
                    error(path, $"Expected {listType.Describe()}, but this is {DescribeJson(value)}.");
                    writer.WriteStartArray();
                    writer.WriteEndArray();
                    return;
                }

                if (depth >= MaxDepth)
                {
                    error(path, $"Value is nested deeper than {MaxDepth} levels.");
                    writer.WriteStartArray();
                    writer.WriteEndArray();
                    return;
                }

                writer.WriteStartArray();
                int idx = 0;
                foreach (JsonElement item in value.EnumerateArray())
                {
                    WriteValidatedJson(writer, item, listType.Item, $"{path}[{idx++}]", depth + 1, ref nodes, error);
                }

                writer.WriteEndArray();
                return;

            case ScriptMapType mapType:
                if (value.ValueKind != JsonValueKind.Object)
                {
                    error(path, $"Expected {mapType.Describe()}, but this is {DescribeJson(value)}.");
                    writer.WriteStartObject();
                    writer.WriteEndObject();
                    return;
                }

                if (depth >= MaxDepth)
                {
                    error(path, $"Value is nested deeper than {MaxDepth} levels.");
                    writer.WriteStartObject();
                    writer.WriteEndObject();
                    return;
                }

                writer.WriteStartObject();
                foreach (JsonProperty property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteValidatedJson(writer, property.Value, mapType.Value, $"{path}.{property.Name}", depth + 1, ref nodes, error);
                }

                writer.WriteEndObject();
                return;

            case ScriptTaggedType taggedType:
                if (value.ValueKind != JsonValueKind.Object)
                {
                    error(path, $"Expected a tagged record, but this is {DescribeJson(value)}.");
                    writer.WriteNullValue();
                    return;
                }

                if (!value.TryGetProperty(taggedType.Tag, out JsonElement tagValue)
                    || tagValue.ValueKind != JsonValueKind.String
                    || !taggedType.Variants.TryGetValue(tagValue.GetString()!, out ScriptRecordType? variant))
                {
                    error($"{path}.{taggedType.Tag}", $"Expected one of {string.Join(", ", taggedType.Variants.Keys.Select(ScriptSchemaType.QuoteTsString))}.");
                    writer.WriteNullValue();
                    return;
                }

                nodes--;
                WriteValidatedJson(writer, value, variant, path, depth, ref nodes, error);
                return;

            case ScriptAnyJsonType:
                nodes--;
                WriteUntypedJson(writer, value, path, depth, ref nodes, error);
                return;

            case ScriptUnionType unionType:
                WriteValidatedUnionJson(writer, value, unionType, path, depth, ref nodes, error);
                return;

            case ScriptRecordType recordType:
                if (value.ValueKind != JsonValueKind.Object)
                {
                    error(path, $"Expected {recordType.Describe()}, but this is {DescribeJson(value)}.");
                    writer.WriteStartObject();
                    writer.WriteEndObject();
                    return;
                }

                if (depth >= MaxDepth)
                {
                    error(path, $"Value is nested deeper than {MaxDepth} levels.");
                    writer.WriteStartObject();
                    writer.WriteEndObject();
                    return;
                }

                HashSet<string> allowed = recordType.Fields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
                if (!recordType.Open)
                {
                    foreach (JsonProperty property in value.EnumerateObject())
                    {
                        if (!allowed.Contains(property.Name))
                        {
                            string known = recordType.Fields.Count == 0 ? "(none)" : string.Join(", ", recordType.Fields.Select(f => f.Name));
                            error($"{path}.{property.Name}", $"'{property.Name}' is not a field of {recordType.Describe()}. Fields: {known}.");
                        }
                    }
                }

                writer.WriteStartObject();
                foreach (ScriptRecordField field in recordType.Fields)
                {
                    if (value.TryGetProperty(field.Name, out JsonElement fieldValue))
                    {
                        writer.WritePropertyName(field.Name);
                        WriteValidatedJson(writer, fieldValue, field.Type, $"{path}.{field.Name}", depth + 1, ref nodes, error);
                    }
                    else if (field.Type.Nullable)
                    {
                        if (!recordType.Open)
                        {
                            writer.WritePropertyName(field.Name);
                            if (++nodes > MaxNodes)
                            {
                                error($"{path}.{field.Name}", $"Value exceeds the structured script limit ({MaxNodes} values).");
                            }

                            writer.WriteNullValue();
                        }
                    }
                    else
                    {
                        writer.WritePropertyName(field.Name);
                        error($"{path}.{field.Name}", $"Missing required field \"{field.Name}\" ({field.Type.Describe()}).");
                        writer.WriteNullValue();
                    }
                }

                if (recordType.Open)
                {
                    foreach (JsonProperty extra in value.EnumerateObject().Where(p => !allowed.Contains(p.Name)).OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        writer.WritePropertyName(extra.Name);
                        WriteUntypedJson(writer, extra.Value, $"{path}.{extra.Name}", depth + 1, ref nodes, error);
                    }
                }

                writer.WriteEndObject();
                return;
        }
    }

    private static void WriteUntypedJson(Utf8JsonWriter writer, JsonElement value, string path, int depth, ref int nodes, Action<string, string> error)
    {
        if (++nodes > MaxNodes)
        {
            error(path, $"Value exceeds the structured script limit ({MaxNodes} values).");
            writer.WriteNullValue();
            return;
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
                writer.WriteNullValue();
                return;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                return;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                return;
            case JsonValueKind.String:
                writer.WriteStringValue(value.GetString()!);
                return;
            case JsonValueKind.Number:
                if (!TryReadRoundedNumber(value, out decimal dec))
                {
                    error(path, $"Number {value.GetRawText()} is out of range for deterministic script storage.");
                    writer.WriteNumberValue(0);
                    return;
                }

                writer.WriteNumberValue(dec);
                return;
            case JsonValueKind.Array:
                if (depth >= MaxDepth)
                {
                    error(path, $"Value is nested deeper than {MaxDepth} levels.");
                    writer.WriteStartArray();
                    writer.WriteEndArray();
                    return;
                }

                writer.WriteStartArray();
                int index = 0;
                foreach (JsonElement item in value.EnumerateArray())
                {
                    WriteUntypedJson(writer, item, $"{path}[{index++}]", depth + 1, ref nodes, error);
                }

                writer.WriteEndArray();
                return;
            case JsonValueKind.Object:
                if (depth >= MaxDepth)
                {
                    error(path, $"Value is nested deeper than {MaxDepth} levels.");
                    writer.WriteStartObject();
                    writer.WriteEndObject();
                    return;
                }

                writer.WriteStartObject();
                foreach (JsonProperty property in value.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteUntypedJson(writer, property.Value, $"{path}.{property.Name}", depth + 1, ref nodes, error);
                }

                writer.WriteEndObject();
                return;
            default:
                error(path, $"Unsupported JSON value {value.ValueKind}.");
                writer.WriteNullValue();
                return;
        }
    }

    private static void WriteValidatedScript(Utf8JsonWriter writer, JsValue value, ScriptSchemaType type, string path, HashSet<ObjectInstance> visiting, int depth, ref int nodes, bool omitUndefined = false)
    {
        if (++nodes > MaxNodes)
        {
            throw new ScriptValueException($"{path} exceeds the structured script limit ({MaxNodes} values)");
        }

        if (value.IsNull() || value.IsUndefined())
        {
            if (type.Nullable || type is ScriptAnyJsonType)
            {
                writer.WriteNullValue();
                return;
            }

            throw new ScriptValueException($"{path} must be {type.Describe()}, but the script gave {(value.IsUndefined() ? "undefined" : "null")}");
        }

        switch (type)
        {
            case ScriptAnyJsonType:
                nodes--;
                WriteUntypedScript(writer, value, path, visiting, depth, ref nodes);
                return;

            case ScriptUnionType unionType:
                WriteValidatedUnionScript(writer, value, unionType, path, visiting, depth, ref nodes, omitUndefined);
                return;

            case ScriptPrimitiveType { Kind: ScriptPrimitive.Number }:
                if (!value.IsNumber())
                {
                    throw new ScriptValueException($"{path} must be {type.Describe()}, but the script gave {DescribeScript(value)}");
                }

                writer.WriteNumberValue(ScriptValues.Number(value.AsNumber(), path));
                return;

            case ScriptPrimitiveType { Kind: ScriptPrimitive.Boolean }:
                if (!value.IsBoolean())
                {
                    throw new ScriptValueException($"{path} must be {type.Describe()}, but the script gave {DescribeScript(value)}");
                }

                writer.WriteBooleanValue(value.AsBoolean());
                return;

            case ScriptPrimitiveType { Kind: ScriptPrimitive.String }:
                if (!value.IsString())
                {
                    throw new ScriptValueException($"{path} must be {type.Describe()}, but the script gave {DescribeScript(value)}");
                }

                writer.WriteStringValue(value.AsString());
                return;

            case ScriptEnumType enumType:
                if (!value.IsString() || !enumType.Values.Contains(value.AsString(), StringComparer.Ordinal))
                {
                    throw new ScriptValueException($"{path} must be one of {enumType.Describe()}, but the script gave {DescribeScript(value)}");
                }

                writer.WriteStringValue(value.AsString());
                return;

            case ScriptListType listType:
                if (!value.IsArray())
                {
                    throw new ScriptValueException($"{path} must be {listType.Describe()}, but the script gave {DescribeScript(value)}");
                }

                if (depth >= MaxDepth)
                {
                    throw new ScriptValueException($"{path} is nested deeper than {MaxDepth} levels");
                }

                ArrayInstance array = value.AsArray();
                if (!visiting.Add(array))
                {
                    throw new ScriptValueException($"{path} contains a circular reference");
                }

                try
                {
                    double rawLength = array.Get("length").AsNumber();
                    if (!double.IsFinite(rawLength) || rawLength < 0 || rawLength > MaxNodes || nodes + (long)rawLength > MaxNodes)
                    {
                        throw new ScriptValueException($"{path} array length ({rawLength}) exceeds the structured script limit ({MaxNodes} values)");
                    }

                    uint length = (uint)rawLength;
                    writer.WriteStartArray();
                    for (uint index = 0; index < length; index++)
                    {
                        JsValue item = array.Get(index.ToString(CultureInfo.InvariantCulture));
                        WriteValidatedScript(writer, item, listType.Item, $"{path}[{index}]", visiting, depth + 1, ref nodes, omitUndefined);
                    }

                    writer.WriteEndArray();
                }
                finally
                {
                    visiting.Remove(array);
                }

                return;

            case ScriptMapType mapType:
                if (!IsPlainObject(value))
                {
                    throw new ScriptValueException($"{path} must be {mapType.Describe()}, but the script gave {DescribeScript(value)}");
                }

                if (depth >= MaxDepth)
                {
                    throw new ScriptValueException($"{path} is nested deeper than {MaxDepth} levels");
                }

                ObjectInstance mapObj = value.AsObject();
                if (!visiting.Add(mapObj))
                {
                    throw new ScriptValueException($"{path} contains a circular reference");
                }

                try
                {
                    List<string> keys = [];
                    foreach (JsValue key in mapObj.GetOwnPropertyKeys(Types.String))
                    {
                        if (mapObj.GetOwnProperty(key).Enumerable)
                        {
                            keys.Add(key.AsString());
                        }
                    }

                    keys.Sort(StringComparer.Ordinal);
                    writer.WriteStartObject();
                    foreach (string key in keys)
                    {
                        JsValue entry = mapObj.Get(key);
                        if (entry.IsUndefined())
                        {
                            continue;
                        }

                        writer.WritePropertyName(key);
                        WriteValidatedScript(writer, entry, mapType.Value, $"{path}.{key}", visiting, depth + 1, ref nodes, omitUndefined);
                    }

                    writer.WriteEndObject();
                }
                finally
                {
                    visiting.Remove(mapObj);
                }

                return;

            case ScriptTaggedType taggedType:
                if (!IsPlainObject(value))
                {
                    throw new ScriptValueException($"{path} must be a tagged record, but the script gave {DescribeScript(value)}");
                }

                ObjectInstance taggedObject = value.AsObject();
                JsValue tagValue = taggedObject.HasOwnProperty(taggedType.Tag) ? taggedObject.Get(taggedType.Tag) : JsValue.Undefined;
                if (!tagValue.IsString() || !taggedType.Variants.TryGetValue(tagValue.AsString(), out ScriptRecordType? variant))
                {
                    throw new ScriptValueException($"{path}.{taggedType.Tag} must be one of {string.Join(", ", taggedType.Variants.Keys.Select(ScriptSchemaType.QuoteTsString))}");
                }

                nodes--;
                WriteValidatedScript(writer, value, variant, path, visiting, depth, ref nodes, omitUndefined);
                return;

            case ScriptRecordType recordType:
                if (!IsPlainObject(value))
                {
                    throw new ScriptValueException($"{path} must be {recordType.Describe()}, but the script gave {DescribeScript(value)}");
                }

                if (depth >= MaxDepth)
                {
                    throw new ScriptValueException($"{path} is nested deeper than {MaxDepth} levels");
                }

                ObjectInstance recObj = value.AsObject();
                if (!visiting.Add(recObj))
                {
                    throw new ScriptValueException($"{path} contains a circular reference");
                }

                try
                {
                    HashSet<string> allowed = recordType.Fields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
                    List<string> extraKeys = [];
                    foreach (JsValue key in recObj.GetOwnPropertyKeys(Types.String))
                    {
                        if (!recObj.GetOwnProperty(key).Enumerable)
                        {
                            continue;
                        }

                        string name = key.AsString();
                        JsValue prop = recObj.Get(name);
                        if (!prop.IsUndefined() && !allowed.Contains(name))
                        {
                            if (recordType.Open)
                            {
                                extraKeys.Add(name);
                            }
                            else
                            {
                                string known = recordType.Fields.Count == 0 ? "(none)" : string.Join(", ", recordType.Fields.Select(f => f.Name));
                                throw new ScriptValueException($"{path}.{name} is not a field of {recordType.Describe()}; fields: {known}");
                            }
                        }
                    }

                    writer.WriteStartObject();
                    List<ScriptRecordField>? missingRequired = null;
                    foreach (ScriptRecordField field in recordType.Fields)
                    {
                        JsValue prop = recObj.HasOwnProperty(field.Name) ? recObj.Get(field.Name) : JsValue.Undefined;
                        if (prop.IsUndefined())
                        {
                            if (field.Type.Nullable)
                            {
                                if (!omitUndefined && !recordType.Open)
                                {
                                    writer.WritePropertyName(field.Name);
                                    if (++nodes > MaxNodes)
                                    {
                                        throw new ScriptValueException($"{path}.{field.Name} exceeds the structured script limit ({MaxNodes} values)");
                                    }

                                    writer.WriteNullValue();
                                }
                            }
                            else
                            {
                                missingRequired ??= [];
                                missingRequired.Add(field);
                            }
                        }
                        else
                        {
                            writer.WritePropertyName(field.Name);
                            WriteValidatedScript(writer, prop, field.Type, $"{path}.{field.Name}", visiting, depth + 1, ref nodes, omitUndefined);
                        }
                    }

                    if (missingRequired is not null)
                    {
                        ScriptRecordField firstMissing = missingRequired[0];
                        throw new ScriptValueException($"{path}.{firstMissing.Name} is missing required field \"{firstMissing.Name}\" ({firstMissing.Type.Describe()})");
                    }

                    if (extraKeys.Count > 0)
                    {
                        extraKeys.Sort(StringComparer.Ordinal);
                        foreach (string extra in extraKeys)
                        {
                            writer.WritePropertyName(extra);
                            WriteUntypedScript(writer, recObj.Get(extra), $"{path}.{extra}", visiting, depth + 1, ref nodes);
                        }
                    }

                    writer.WriteEndObject();
                }
                finally
                {
                    visiting.Remove(recObj);
                }

                return;
        }
    }

    private static bool MatchesScriptKind(JsValue value, ScriptSchemaType schema) => schema switch
    {
        ScriptAnyJsonType => true,
        ScriptPrimitiveType { Kind: ScriptPrimitive.Number } => value.IsNumber(),
        ScriptPrimitiveType { Kind: ScriptPrimitive.Boolean } => value.IsBoolean(),
        ScriptPrimitiveType { Kind: ScriptPrimitive.String } or ScriptEnumType => value.IsString(),
        ScriptListType => value.IsArray(),
        ScriptMapType or ScriptRecordType or ScriptTaggedType => IsPlainObject(value),
        ScriptUnionType nested => nested.Options.Any(option => MatchesScriptKind(value, option)),
        _ => false,
    };

    private static bool MatchesJsonKind(JsonElement value, ScriptSchemaType schema) => schema switch
    {
        ScriptAnyJsonType => true,
        ScriptPrimitiveType { Kind: ScriptPrimitive.Number } => value.ValueKind == JsonValueKind.Number,
        ScriptPrimitiveType { Kind: ScriptPrimitive.Boolean } => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        ScriptPrimitiveType { Kind: ScriptPrimitive.String } or ScriptEnumType => value.ValueKind == JsonValueKind.String,
        ScriptListType => value.ValueKind == JsonValueKind.Array,
        ScriptMapType or ScriptRecordType or ScriptTaggedType => value.ValueKind == JsonValueKind.Object,
        ScriptUnionType nested => nested.Options.Any(option => MatchesJsonKind(value, option)),
        _ => false,
    };

    private static void WriteValidatedUnionScript(Utf8JsonWriter writer, JsValue value, ScriptUnionType unionType, string path, HashSet<ObjectInstance> visiting, int depth, ref int nodes, bool omitUndefined)
    {
        List<ScriptSchemaType> matching = unionType.Options.Where(option => MatchesScriptKind(value, option)).ToList();
        if (matching.Count == 0)
        {
            throw new ScriptValueException($"{path} must be {unionType.Describe()}, but the script gave {DescribeScript(value)}");
        }

        if (matching.Count == 1)
        {
            nodes--;
            WriteValidatedScript(writer, value, matching[0], path, visiting, depth, ref nodes, omitUndefined);
            return;
        }

        ScriptValueException? bestError = null;
        (int MatchedRequired, int KnownMatches, int UnknownKeys) bestScore = (-1, -1, int.MaxValue);
        ObjectInstance? objInstance = IsPlainObject(value) ? value.AsObject() : null;
        HashSet<string>? presentKeys = null;
        if (objInstance is not null)
        {
            presentKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsValue key in objInstance.GetOwnPropertyKeys(Types.String))
            {
                if (objInstance.GetOwnProperty(key).Enumerable && !objInstance.Get(key).IsUndefined())
                {
                    presentKeys.Add(key.AsString());
                }
            }
        }

        foreach (ScriptSchemaType candidate in matching)
        {
            int trialNodes = nodes - 1;
            using MemoryStream trialBuffer = new();
            try
            {
                using (Utf8JsonWriter trialWriter = new(trialBuffer, JsonWriterOptions))
                {
                    WriteValidatedScript(trialWriter, value, candidate, path, visiting, depth, ref trialNodes, omitUndefined);
                }

                nodes = trialNodes;
                using JsonDocument doc = JsonDocument.Parse(trialBuffer.ToArray());
                doc.RootElement.WriteTo(writer);
                return;
            }
            catch (ScriptValueException ex)
            {
                (int MatchedRequired, int KnownMatches, int UnknownKeys) score = (0, 0, 0);
                if (presentKeys is not null && candidate is ScriptRecordType rec)
                {
                    HashSet<string> allowed = rec.Fields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
                    int matchedRequired = rec.Fields.Count(f => !f.Type.Nullable && presentKeys.Contains(f.Name));
                    int knownMatches = presentKeys.Count(allowed.Contains);
                    int unknownKeys = rec.Open ? 0 : presentKeys.Count - knownMatches;
                    score = (matchedRequired, knownMatches, unknownKeys);
                }

                bool better = bestError is null
                    || score.MatchedRequired > bestScore.MatchedRequired
                    || (score.MatchedRequired == bestScore.MatchedRequired && score.UnknownKeys < bestScore.UnknownKeys)
                    || (score.MatchedRequired == bestScore.MatchedRequired && score.UnknownKeys == bestScore.UnknownKeys && score.KnownMatches > bestScore.KnownMatches);
                if (better)
                {
                    bestScore = score;
                    bestError = ex;
                }
            }
        }

        throw bestError ?? new ScriptValueException($"{path} must be {unionType.Describe()}, but the script gave {DescribeScript(value)}");
    }

    private static void WriteValidatedUnionJson(Utf8JsonWriter writer, JsonElement value, ScriptUnionType unionType, string path, int depth, ref int nodes, Action<string, string> error)
    {
        List<ScriptSchemaType> matching = unionType.Options.Where(option => MatchesJsonKind(value, option)).ToList();
        if (matching.Count == 0)
        {
            error(path, $"Expected {unionType.Describe()}, but this is {DescribeJson(value)}.");
            writer.WriteNullValue();
            return;
        }

        if (matching.Count == 1)
        {
            nodes--;
            WriteValidatedJson(writer, value, matching[0], path, depth, ref nodes, error);
            return;
        }

        List<(string At, string Message)>? firstErrors = null;
        foreach (ScriptSchemaType candidate in matching)
        {
            int trialNodes = nodes - 1;
            List<(string At, string Message)> trialErrors = [];
            using MemoryStream trialBuffer = new();
            using (Utf8JsonWriter trialWriter = new(trialBuffer, JsonWriterOptions))
            {
                WriteValidatedJson(trialWriter, value, candidate, path, depth, ref trialNodes, (at, msg) => trialErrors.Add((at, msg)));
            }

            if (trialErrors.Count == 0)
            {
                nodes = trialNodes;
                using JsonDocument doc = JsonDocument.Parse(trialBuffer.ToArray());
                doc.RootElement.WriteTo(writer);
                return;
            }

            firstErrors ??= trialErrors;
        }

        if (firstErrors is not null)
        {
            foreach ((string at, string msg) in firstErrors)
            {
                error(at, msg);
            }
        }
        else
        {
            error(path, $"Expected {unionType.Describe()}, but this is {DescribeJson(value)}.");
        }

        writer.WriteNullValue();
    }

    private static bool TryReadRoundedNumber(JsonElement value, out decimal rounded)
    {
        if (value.TryGetDecimal(out decimal dec))
        {
            rounded = Math.Round(dec, ScriptValues.Decimals, MidpointRounding.ToEven);
            return true;
        }

        if (value.TryGetDouble(out double dbl) && double.IsFinite(dbl) && Math.Abs(dbl) <= 7.9e27)
        {
            rounded = Math.Round((decimal)dbl, ScriptValues.Decimals, MidpointRounding.ToEven);
            return true;
        }

        rounded = 0;
        return false;
    }

    private static JsValue ToScriptArray(Engine engine, JsonElement array)
    {
        int length = array.GetArrayLength();
        JsValue[] items = new JsValue[length];
        int index = 0;
        foreach (JsonElement item in array.EnumerateArray())
        {
            items[index++] = ToScript(engine, item);
        }

        JsArray result = new(engine, items);
        Freeze(engine, result);
        return result;
    }

    private static JsValue ToScriptObject(Engine engine, JsonElement obj)
    {
        JsObject result = new(engine);
        foreach (JsonProperty property in obj.EnumerateObject())
        {
            // Define own data properties rather than invoking [[Set]] so keys like "__proto__"
            // remain ordinary own data properties instead of mutating the object's prototype.
            result.DefineOwnProperty(property.Name, new PropertyDescriptor(ToScript(engine, property.Value), writable: true, enumerable: true, configurable: true));
        }

        Freeze(engine, result);
        return result;
    }

    private static JsonArray ToJsonArrayNode(JsonElement array)
    {
        JsonArray result = [];
        foreach (JsonElement item in array.EnumerateArray())
        {
            result.Add(ToJsonNode(item));
        }

        return result;
    }

    private static JsonObject ToJsonObjectNode(JsonElement obj)
    {
        JsonObject result = [];
        foreach (JsonProperty property in obj.EnumerateObject())
        {
            result[property.Name] = ToJsonNode(property.Value);
        }

        return result;
    }

    private static void Freeze(Engine engine, ObjectInstance value)
    {
        engine.Call(engine.Global.Get("Object").AsObject().Get("freeze"), JsValue.Undefined, [value]);
    }

    private static string DescribeJson(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => $"the string \"{value.GetString()}\"",
        JsonValueKind.Number => $"number {value.GetRawText()}",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null => "null",
        JsonValueKind.Array => "an array",
        JsonValueKind.Object => "an object",
        _ => value.ValueKind.ToString().ToLowerInvariant(),
    };

    private static bool IsPlainObject(JsValue value)
    {
        if (!value.IsObject() || value.IsArray() || value.IsCallable())
        {
            return false;
        }

        // Plain object literals and Object.create(null) are exact JsObject instances in Jint.
        // Specialized built-ins (Map, Set, Date, RegExp, Error, Promise, TypedArray, boxed primitives)
        // are distinct ObjectInstance subclasses whose internal slots cannot be preserved as JSON objects.
        return value.AsObject().GetType() == typeof(JsObject);
    }

    private static string DescribeScript(JsValue value)
    {
        if (value.IsUndefined())
        {
            return "undefined";
        }

        if (value.IsNull())
        {
            return "null";
        }

        if (value.IsArray())
        {
            return "an array";
        }

        if (value.IsString())
        {
            return $"the string \"{value.AsString()}\"";
        }

        if (value.IsObject() && !value.IsCallable() && value.AsObject().GetType() != typeof(JsObject))
        {
            string typeName = value.AsObject().GetType().Name;
            if (typeName.StartsWith("Js", StringComparison.Ordinal) && typeName.Length > 2)
            {
                typeName = typeName[2..];
            }
            else if (typeName.EndsWith("Instance", StringComparison.Ordinal) && typeName.Length > 8)
            {
                typeName = typeName[..^8];
            }

            return $"a {typeName}";
        }

        return $"{value.Type.ToString().ToLowerInvariant()} {value}";
    }
}
