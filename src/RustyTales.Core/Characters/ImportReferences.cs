using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;

namespace RustyTales.Core.Characters;

/// <summary>
/// Copies a character's JSON with each reference moved to the target modules' own
/// definition: one the target doesn't have under the module the character names, but
/// does have under another, gets that one's ID. Which values are references comes from
/// <see cref="CharacterFile.DataFields"/>, so a new character field needs nothing here.
/// </summary>
internal static class ImportReferences
{
    private static readonly HashSet<string> OwnFields = new(["format", "modules", "definition", "acts_as", .. CharacterFile.DataFields.Select(field => field.Name)], StringComparer.Ordinal);

    private static readonly ObjectKind ActsAsKind = new(
    [
        new("class", new ReferenceKind("class"), false, "Class they act as."),
        new("level", new IntegerKind(), false, "Level they act as."),
    ]);

    /// <summary>What a copy of an item holds that names definitions; its other fields are plain values.</summary>
    private static readonly Dictionary<string, FieldKind> ItemFields = new(StringComparer.Ordinal)
    {
        ["item"] = new ReferenceKind("item"),
        ["contents"] = new ListKind(new OrNullKind(new ItemEntryKind())),
        ["spells"] = new ListKind(new ReferenceKind("spell")),
    };

    static ImportReferences()
    {
        foreach (Field field in CharacterFile.DataFields.Where(field => ConditionSet.JsonFields.Contains(field.Name)))
        {
            ItemFields[field.Name] = field.Kind;
        }
    }

    public static JsonObject Remap(JsonElement character, RuleSet rules, List<string> log)
    {
        JsonObject copy = [];
        foreach (JsonProperty property in character.EnumerateObject())
        {
            if (!OwnFields.Contains(property.Name))
            {
                log.Add($"Left out '{property.Name}' (not a character field).");
                continue;
            }

            FieldKind? kind = property.Name == "acts_as"
                ? ActsAsKind
                : CharacterFile.DataFields.FirstOrDefault(field => field.Name == property.Name)?.Kind;
            copy[property.Name] = Copy(property.Value, kind, rules, log);
        }

        return copy;
    }

    /// <summary>The JSON as it is. A key given twice keeps its last value.</summary>
    public static JsonNode? Plain(JsonElement value) => Copy(value, null, null, []);

    private static JsonNode? Copy(JsonElement value, FieldKind? kind, RuleSet? rules, List<string> log)
    {
        if (kind is OrNullKind optional)
        {
            kind = optional.Inner;
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
                return null;

            case JsonValueKind.String:
                string? type = kind switch
                {
                    ReferenceKind reference => reference.DefinitionType,
                    ItemEntryKind => "item",
                    _ => null,
                };
                return type is null ? value.GetString() : Move(value.GetString()!, type, rules!, log);

            case JsonValueKind.Array:
                JsonArray list = [];
                foreach (JsonElement entry in value.EnumerateArray())
                {
                    list.Add(Copy(entry, (kind as ListKind)?.Item, rules, log));
                }

                return list;

            case JsonValueKind.Object:
                JsonObject copy = [];
                foreach (JsonProperty property in value.EnumerateObject())
                {
                    string name = kind is MapKind { Key: ReferenceKind key } ? Move(property.Name, key.DefinitionType, rules!, log) : property.Name;
                    FieldKind? inner = kind switch
                    {
                        MapKind map => map.Value,
                        ObjectKind shape => shape.Fields.FirstOrDefault(field => field.Name == property.Name)?.Kind,
                        ItemEntryKind => ItemFields.GetValueOrDefault(property.Name),
                        _ => null,
                    };
                    copy[name] = Copy(property.Value, inner, rules, log);
                }

                return copy;

            default:
                return JsonValue.Create(value);
        }
    }

    private static string Move(string reference, string typeName, RuleSet rules, List<string> log)
    {
        if (DefinitionTypes.Find(typeName) is not DefinitionType type || rules.Find(type, reference, out _) is not null)
        {
            return reference;
        }

        string local = reference[(reference.IndexOf(':') + 1)..];
        if (rules.OfType(type).FirstOrDefault(definition => definition.Id == local) is not Definition found)
        {
            return reference;
        }

        log.Add($"Remapped {typeName} '{reference}' to '{found.QualifiedId}'.");
        return found.QualifiedId;
    }
}
