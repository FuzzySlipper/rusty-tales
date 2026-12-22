using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Characters;

/// <summary>
/// How a <c>character</c> definition holds character data: which block each field is in, reading one into the
/// character that everyone made from it starts as, and writing a character out as a definition.
/// </summary>
public static class CharacterDefinitions
{
    /// <summary>A field of a definition's block (null for the definition itself) and the character data field it holds.</summary>
    private sealed record Placed(string? Block, string Name, string Data)
    {
        public string Path => Block is null ? $"$.{Name}" : $"$.{Block}.{Name}";
    }

    private static readonly IReadOnlyList<Placed> Layout =
    [
        .. In(null, "name", "race", "age", "tags", "traits", "portrait", "look", "maps", "bitsets", "story_flags", "capabilities", "keep"),
        .. In(
            "vitals", "tracks", "pools", "conditions", "condition_values", "condition_expiry_days", "condition_expiry_steps", "condition_expiry_ms",
            "condition_expiry_game_ms", "condition_next_emit_ms", "condition_next_turn_ms", "dead"),
        .. In(
            "progression", "creation", "lifepath", "career_terms", "levels", "class_experience", "left_classes", "experience", "stat_bonuses",
            "keyed_modifiers", "skill_allocations", "skill_point_options", "skill_points_committed", "skill_marks", "skill_points", "ranked_skills",
            "promotions", "milestone_features", "uses_former_classes", "forfeits_experience"),
        .. In("belongings", "equipment", "pack", "balances"),
        new("faction", "id", "faction"),
        new("faction", "attitudes", "attitudes"),
        new("spells", "known", "spells"),
        .. In("spells", "memorised", "prepared"),
        new("spells", "retained", "retained_spells"),
        new("combat", "control", "combat_control"),
    ];

    /// <summary>The definition fields of <paramref name="block"/> that hold character data.</summary>
    internal static IEnumerable<Field> FieldsOf(string? block)
    {
        foreach (Placed placed in Layout.Where(placed => placed.Block == block))
        {
            Field data = CharacterFile.DataFields.First(field => field.Name == placed.Data);
            FieldKind kind = placed.Data switch
            {
                "tracks" => new MapKind(new SharedIdKind("track"), new TrackEntryKind()),
                "balances" => new MapKind(new SharedIdKind("currency"), new NumberKind()),
                _ => data.Kind,
            };
            yield return data with { Name = placed.Name, Kind = kind, Required = false };
        }
    }

    /// <summary>What defeating someone made from <paramref name="definition"/> is worth.</summary>
    internal static decimal ExperienceFor(Definition definition) => definition.TryGet("combat.xp", out JsonElement xp) ? xp.GetDecimal() : 0;

    /// <summary>The loot tables of those defeated, one for each that has one.</summary>
    internal static IEnumerable<Definition> LootTables(RuleSet rules, IEnumerable<Definition> defeated) =>
        defeated.Select(definition => rules.TryReference(definition, "$.combat.loot_table")).OfType<Definition>();

    /// <summary>Writes <paramref name="character"/> as it is now as a definition others can be made from.</summary>
    public static string ToJson(Character character, string id)
    {
        JsonObject data = JsonNode.Parse(CharacterFile.ToJson(character))!.AsObject();
        JsonObject definition = new() { ["type"] = DefinitionTypes.Character.Name, ["id"] = id };
        foreach (IGrouping<string?, Placed> block in Layout.GroupBy(placed => placed.Block))
        {
            JsonObject into = block.Key is null ? definition : new JsonObject();
            foreach (Placed placed in block)
            {
                if (data.TryGetPropertyValue(placed.Data, out JsonNode? value))
                {
                    into[placed.Name] = value?.DeepClone();
                }
            }

            if (block.Key == "combat" && data["acts_as"] is JsonNode acting)
            {
                into["acts_as"] = acting.DeepClone();
            }

            if (block.Key is string name && into.Count > 0)
            {
                definition[name] = into;
            }

            if (block.Key == "vitals" && data["attributes"] is JsonObject { Count: > 0 } attributes)
            {
                definition["stats"] = attributes.DeepClone();
            }
        }

        return definition.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>Reads character definitions into the characters their own start as, reporting what is wrong at the definition's own paths.</summary>
    internal static void Check(RuleSet rules, IEnumerable<Definition> definitions, List<ModuleDiagnostic> problems)
    {
        foreach (Definition definition in definitions.Where(definition => definition.Type == DefinitionTypes.Character))
        {
            JsonObject data = DataOf(rules, definition);
            data["modules"] = new JsonArray(rules.ModuleRules.Modules.Where(module => rules.VisibleModules[definition.Module].Contains(module.Manifest.Id))
                .Select(module => (JsonNode)new JsonObject { ["id"] = module.Manifest.Id, ["version"] = module.Manifest.Version.ToString() }).ToArray());
            using JsonDocument document = JsonDocument.Parse(data.ToJsonString());
            Character? character = CharacterFile.ReadDefined(document.RootElement, rules, (path, message) =>
            {
                (string module, string file, string at) = definition.DiagnosticLocation(PathIn(path));
                problems.Add(new ModuleDiagnostic("character.definition", message, module, file, at));
            });
            if (character is not null)
            {
                rules.Prototypes[definition] = character;
            }
        }

        LevelPlan.Check(rules, definitions, problems);
    }

    /// <summary>The definition's fixed values as character data, with every reference in full. What it leaves to dice isn't there yet.</summary>
    private static JsonObject DataOf(RuleSet rules, Definition definition)
    {
        Dictionary<(string Path, bool Key), Definition> references = [];
        foreach (ReferenceSite site in definition.References.Where(site => site.Kind is ReferenceKind))
        {
            if (rules.TryReference(definition, site.JsonPath) is Definition target)
            {
                references[(site.JsonPath, site.IsMapKey)] = target;
            }
        }

        JsonObject data = new() { ["format"] = CharacterFile.CurrentFormat, ["definition"] = definition.QualifiedId };
        foreach (Placed placed in Layout)
        {
            if (definition.TryGet(placed.Path[2..], out JsonElement value))
            {
                data[placed.Data] = InFull(JsonNode.Parse(value.GetRawText()), placed.Path, references);
            }
        }

        if (data["tracks"] is JsonObject tracks)
        {
            foreach (string rolled in tracks.Where(entry => entry.Value is not JsonObject).Select(entry => entry.Key).ToList())
            {
                tracks.Remove(rolled);
            }
        }
        else
        {
            data["tracks"] = new JsonObject();
        }

        JsonObject attributes = [];
        if (definition.TryGet("stats", out JsonElement stats))
        {
            foreach (JsonProperty stat in stats.EnumerateObject().Where(stat => rules.Stats.TryGetValue(stat.Name, out Stat? found) && found.IsAttribute))
            {
                if (Constant(stat.Value) is decimal score)
                {
                    attributes[stat.Name] = score;
                }
            }
        }

        data["attributes"] = attributes;
        if (definition.TryGet("combat.acts_as", out JsonElement acting))
        {
            data["acts_as"] = InFull(JsonNode.Parse(acting.GetRawText()), "$.combat.acts_as", references);
        }

        return data;
    }

    private static decimal? Constant(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => value.GetDecimal(),
        JsonValueKind.String when decimal.TryParse(value.GetString(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal number) => number,
        _ => null,
    };

    /// <summary>The same JSON with each reference as character data writes it: a track or currency by its ID, the rest as "module:id".</summary>
    private static JsonNode? InFull(JsonNode? node, string path, Dictionary<(string Path, bool Key), Definition> references)
    {
        static string Written(Definition target) =>
            target.Type == DefinitionTypes.Track || target.Type == DefinitionTypes.Currency ? target.Id : target.QualifiedId;

        switch (node)
        {
            case JsonObject given:
                JsonObject copy = [];
                foreach ((string key, JsonNode? value) in given)
                {
                    string at = $"{path}.{key}";
                    string name = references.TryGetValue((at, true), out Definition? named) ? Written(named) : key;
                    copy[name] = InFull(value, at, references);
                }

                return copy;
            case JsonArray list:
                return new JsonArray([.. list.Select((entry, index) => InFull(entry, $"{path}[{index}]", references))]);
            default:
                return references.TryGetValue((path, false), out Definition? target) ? JsonValue.Create(Written(target)) : node?.DeepClone();
        }
    }

    /// <summary>Where in a definition the character data at <paramref name="dataPath"/> stands.</summary>
    private static string PathIn(string dataPath)
    {
        string field = Definition.TopLevelField(dataPath) ?? "";
        string rest = dataPath.Length > 2 ? dataPath[(2 + field.Length)..] : "";
        return field switch
        {
            "attributes" => $"$.stats{rest}",
            "acts_as" => $"$.combat.acts_as{rest}",
            _ => Layout.FirstOrDefault(placed => placed.Data == field) is Placed placed ? placed.Path + rest : "$",
        };
    }

    private static IEnumerable<Placed> In(string? block, params string[] fields) => fields.Select(field => new Placed(block, field, field));
}
