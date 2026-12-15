using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Authoring;

/// <summary>
/// One change to a generator: the JSON path of a value, as diagnostics print
/// it from the generator (<c>$.layers[2].fill</c>, <c>$.params.depth</c>), and
/// its new value.
/// </summary>
public sealed record GenEdit(string Path, JsonNode Value)
{
    /// <summary>
    /// Reads <c>&lt;path&gt;=&lt;value&gt;</c>. The value is JSON when it parses
    /// as JSON (<c>0.5</c>, <c>true</c>, <c>[3, 6]</c>, <c>"text"</c>) and
    /// otherwise text, so an expression needs no quotes:
    /// <c>$.layers[0].fill=gen.param.density + 0.1</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The text isn't a path, an equals sign and a value.</exception>
    public static GenEdit Parse(string text)
    {
        int equals = text.IndexOf('=');
        if (equals <= 0)
        {
            throw new ArgumentException($"A change is <path>=<value>, such as $.layers[0].fill=0.5 or $.params.depth=3, but was '{text}'.");
        }

        string path = text[..equals].Trim();
        string valueText = text[(equals + 1)..].Trim();
        GeneratorEditor.Segments(path);
        JsonNode? value;
        try
        {
            value = JsonNode.Parse(valueText);
        }
        catch (JsonException)
        {
            value = JsonValue.Create(valueText);
        }

        if (value is null)
        {
            throw new ArgumentException($"{path}: null isn't a value a generator field takes; give a number, text or a list.");
        }

        return new GenEdit(path, value);
    }

    public override string ToString() => $"{Path}={GeneratorEditor.Format(Value)}";
}

/// <summary>
/// Changes values in a generator's file in place: each edit replaces the text
/// of one value, or adds a field to an object that exists, and leaves every
/// other character of the file alone, so hand formatting survives tuning.
/// <c>tales gen set</c> and the Workbench's procgen view write through it,
/// and <c>tales gen run --set</c> runs its result without writing it.
/// </summary>
public static class GeneratorEditor
{
    private static readonly JsonSerializerOptions ValueOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// The file text with <paramref name="edits"/> made, in order, to generator
    /// <paramref name="generatorId"/>, which is the file's root object or one
    /// object of its root array.
    /// </summary>
    /// <exception cref="ArgumentException">The file holds no such generator, or an edit's path names nothing that can take it.</exception>
    public static string Apply(string fileText, string generatorId, IReadOnlyList<GenEdit> edits)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(fileText);
        List<Segment> root = Root(bytes, generatorId);
        foreach (GenEdit edit in edits)
        {
            List<Segment> path = Segments(edit.Path);
            if (path.Count == 0 || path[0].Name is "type" or "id")
            {
                throw new ArgumentException($"{edit.Path}: a change names a field inside the generator, such as $.layers[0].fill; its type and id stay as they are.");
            }

            byte[] value = Encoding.UTF8.GetBytes(Format(edit.Value));
            if (Span(bytes, [.. root, .. path]) is (int start, int end))
            {
                bytes = [.. bytes[..start], .. value, .. bytes[end..]];
                continue;
            }

            if (path[^1].Name is not string name
                || Span(bytes, [.. root, .. path[..^1]]) is not (int parentStart, int parentEnd)
                || bytes[parentStart] != (byte)'{')
            {
                throw new ArgumentException($"{edit.Path} names nothing in generator '{generatorId}': {Missing(bytes, root, path)}");
            }

            bytes = Insert(bytes, parentStart, parentEnd, name, value);
        }

        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>The value at <paramref name="path"/> in a generator's JSON, or null when nothing is there.</summary>
    public static JsonElement? Read(JsonElement generator, string path)
    {
        JsonElement current = generator;
        foreach (Segment segment in Segments(path))
        {
            if (segment.Name is string name && current.ValueKind == JsonValueKind.Object && current.TryGetProperty(name, out JsonElement child))
            {
                current = child;
            }
            else if (segment.Index is int index && current.ValueKind == JsonValueKind.Array && index < current.GetArrayLength())
            {
                current = current[index];
            }
            else
            {
                return null;
            }
        }

        return current;
    }

    /// <summary>
    /// The values a person tunes, by path: the canvas size, params, attempts
    /// and every number, text and true/false inside a layer (noise settings,
    /// [least, most] pairs, expressions and example rows included), but not a
    /// layer's id, step or note, which name and explain it rather than tune it.
    /// </summary>
    public static List<(string Path, JsonElement Value)> Values(JsonElement generator)
    {
        List<(string, JsonElement)> values = [];
        Collect(generator.GetProperty("size"), "$.size", values);
        if (generator.TryGetProperty("params", out JsonElement parameters))
        {
            Collect(parameters, "$.params", values);
        }

        if (generator.TryGetProperty("attempts", out JsonElement attempts))
        {
            values.Add(("$.attempts", attempts));
        }

        JsonElement layers = generator.GetProperty("layers");
        for (int index = 0; index < layers.GetArrayLength(); index++)
        {
            foreach (JsonProperty field in layers[index].EnumerateObject().Where(field => field.Name is not ("id" or "step" or "note")))
            {
                Collect(field.Value, $"$.layers[{index}].{field.Name}", values);
            }
        }

        return values;
    }

    /// <summary>A value as it is written into the file: numbers and text as JSON, lists and objects on one line.</summary>
    public static string Format(JsonNode value) => value switch
    {
        JsonArray array => $"[{string.Join(", ", array.Select(item => item is null ? "null" : Format(item)))}]",
        JsonObject obj => obj.Count == 0 ? "{}" : $"{{ {string.Join(", ", obj.Select(entry => $"{JsonValue.Create(entry.Key).ToJsonString(ValueOptions)}: {(entry.Value is null ? "null" : Format(entry.Value))}"))} }}",
        _ => value.ToJsonString(ValueOptions),
    };

    internal static List<Segment> Segments(string path)
    {
        if (!path.StartsWith('$'))
        {
            throw new ArgumentException($"'{path}' is not a path. Paths start at the generator, as diagnostics print them: $.layers[2].fill, $.params.depth.");
        }

        List<Segment> segments = [];
        int at = 1;
        while (at < path.Length)
        {
            if (path[at] == '.')
            {
                int end = at + 1;
                while (end < path.Length && (char.IsAsciiLetterOrDigit(path[end]) || path[end] == '_'))
                {
                    end++;
                }

                if (end == at + 1)
                {
                    throw new ArgumentException($"'{path}' has an empty name after '.' at character {at + 1}.");
                }

                segments.Add(new Segment(path[(at + 1)..end], null));
                at = end;
            }
            else if (path[at] == '[')
            {
                int close = path.IndexOf(']', at);
                if (close < 0 || !int.TryParse(path[(at + 1)..close], NumberStyles.None, CultureInfo.InvariantCulture, out int index))
                {
                    throw new ArgumentException($"'{path}' has a bad index at character {at + 1}; indexes are whole numbers, such as $.layers[2].");
                }

                segments.Add(new Segment(null, index));
                at = close + 1;
            }
            else
            {
                throw new ArgumentException($"'{path}' can't be read at character {at + 1} ('{path[at]}'); use .name and [index], such as $.layers[2].noise.scale.");
            }
        }

        return segments;
    }

    private static void Collect(JsonElement value, string path, List<(string, JsonElement)> values)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty entry in value.EnumerateObject())
                {
                    Collect(entry.Value, $"{path}.{entry.Name}", values);
                }

                break;
            case JsonValueKind.Array:
                for (int index = 0; index < value.GetArrayLength(); index++)
                {
                    Collect(value[index], $"{path}[{index}]", values);
                }

                break;
            case JsonValueKind.Number or JsonValueKind.String or JsonValueKind.True or JsonValueKind.False:
                values.Add((path, value));
                break;
        }
    }

    /// <summary>The path of the generator in the file: nothing for a root object, or its index in a root array.</summary>
    private static List<Segment> Root(byte[] bytes, string generatorId)
    {
        using JsonDocument document = JsonDocument.Parse(bytes, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        JsonElement root = document.RootElement;
        if (IsGenerator(root, generatorId))
        {
            return [];
        }

        if (root.ValueKind == JsonValueKind.Array)
        {
            for (int index = 0; index < root.GetArrayLength(); index++)
            {
                if (IsGenerator(root[index], generatorId))
                {
                    return [new Segment(null, index)];
                }
            }
        }

        throw new ArgumentException($"The file holds no generator '{generatorId}'.");
    }

    private static bool IsGenerator(JsonElement element, string generatorId) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty("type", out JsonElement type) && type.ValueKind == JsonValueKind.String && type.GetString() == DefinitionTypes.Generator.Name
        && element.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.String && id.GetString() == generatorId;

    /// <summary>Where the value at <paramref name="path"/> starts and ends in the file's bytes, or null.</summary>
    private static (int Start, int End)? Span(byte[] bytes, IReadOnlyList<Segment> path)
    {
        Utf8JsonReader reader = new(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        reader.Read();
        return Find(ref reader, path, 0);
    }

    private static (int Start, int End)? Find(ref Utf8JsonReader reader, IReadOnlyList<Segment> path, int depth)
    {
        if (depth == path.Count)
        {
            int start = (int)reader.TokenStartIndex;
            reader.Skip();
            return (start, (int)reader.BytesConsumed);
        }

        Segment segment = path[depth];
        if (segment.Name is string name && reader.TokenType == JsonTokenType.StartObject)
        {
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                bool match = reader.ValueTextEquals(name);
                reader.Read();
                if (match)
                {
                    return Find(ref reader, path, depth + 1);
                }

                reader.Skip();
            }
        }
        else if (segment.Index is int index && reader.TokenType == JsonTokenType.StartArray)
        {
            for (int at = 0; reader.Read() && reader.TokenType != JsonTokenType.EndArray; at++)
            {
                if (at == index)
                {
                    return Find(ref reader, path, depth + 1);
                }

                reader.Skip();
            }
        }

        return null;
    }

    /// <summary>
    /// Adds <c>"name": value</c> at the end of the object spanning
    /// [<paramref name="start"/>, <paramref name="end"/>), on its own line at
    /// the last field's indent when the object spans lines.
    /// </summary>
    private static byte[] Insert(byte[] bytes, int start, int end, string name, byte[] value)
    {
        int last = end - 2;
        while (last > start && bytes[last] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            last--;
        }

        byte[] field = [.. Encoding.UTF8.GetBytes($"{JsonValue.Create(name).ToJsonString(ValueOptions)}: "), .. value];
        if (last == start)
        {
            return [.. bytes[..(start + 1)], .. Encoding.UTF8.GetBytes(" "), .. field, .. Encoding.UTF8.GetBytes(" "), .. bytes[(end - 1)..]];
        }

        bool lines = Array.IndexOf(bytes, (byte)'\n', start, end - start) >= 0;
        int lineStart = Array.LastIndexOf(bytes, (byte)'\n', last) + 1;
        int indent = lineStart;
        while (bytes[indent] is (byte)' ' or (byte)'\t')
        {
            indent++;
        }

        byte[] separator = lines ? [.. Encoding.UTF8.GetBytes(",\n"), .. bytes[lineStart..indent]] : Encoding.UTF8.GetBytes(", ");
        return [.. bytes[..(last + 1)], .. separator, .. field, .. bytes[(last + 1)..]];
    }

    /// <summary>Says which part of a path is missing, for an error.</summary>
    private static string Missing(byte[] bytes, List<Segment> root, List<Segment> path)
    {
        for (int length = 1; length <= path.Count; length++)
        {
            if (Span(bytes, [.. root, .. path[..length]]) is null)
            {
                string known = "$" + string.Concat(path[..(length - 1)].Select(segment => segment.ToString()));
                return length == path.Count && path[^1].Name is not null
                    ? $"{known} isn't an object a field can be added to."
                    : $"{known} has no {path[length - 1]}.";
            }
        }

        return "it can't take a value.";
    }

    internal sealed record Segment(string? Name, int? Index)
    {
        public override string ToString() => Name is not null ? $".{Name}" : $"[{Index}]";
    }
}
