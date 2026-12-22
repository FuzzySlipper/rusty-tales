using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;

namespace RustyTales.Core.Definitions;

/// <summary>
/// Checks one definition file's JSON against its definition type. Expressions
/// and references are collected for checking against the whole module set.
/// </summary>
public static partial class DefinitionReader
{
    public static Definition? Read(
        JsonElement root,
        string module,
        string file,
        List<ModuleDiagnostic> diagnostics,
        DomainRegistry domains,
        string rootPath = "$",
        IReadOnlyDictionary<string, FieldOrigin>? fieldOrigins = null,
        IReadOnlyDictionary<string, FieldOrigin>? removedOrigins = null,
        IReadOnlyDictionary<string, ScriptSchemaType>? schemas = null)
    {
        DefinitionType? type = ReadType(root, module, file, rootPath, diagnostics, domains);
        if (type is null)
        {
            return null;
        }

        Reader reader = new(type, domains, module, file, rootPath, fieldOrigins, removedOrigins, schemas, diagnostics);
        return reader.Read(root);
    }

    /// <summary>Every definition type: the RPG's own, then the ones registered domains add.</summary>
    public static IEnumerable<DefinitionType> AllTypes(DomainRegistry domains) => [.. DefinitionTypes.All, .. domains.DefinitionTypes];

    /// <summary>The definition type named <paramref name="name"/>, built in or registered.</summary>
    public static DefinitionType? FindType(string name, DomainRegistry domains) => DefinitionTypes.Find(name) ?? domains.FindType(name);

    /// <summary>The kinds of <paramref name="type"/> its <c>kind</c> field chooses among: built in, then registered.</summary>
    public static IReadOnlyList<DefinitionType> KindsOf(DefinitionType type, DomainRegistry domains)
    {
        IEnumerable<DefinitionType> builtIn = type == DefinitionTypes.Event ? EventTypes.All : [];
        return [.. builtIn, .. domains.KindsOf(type.Name).Select(kind => kind.Shape)];
    }

    /// <summary>
    /// Every field a definition of <paramref name="type"/> takes before its kind's
    /// own: its <c>kind</c> field, when it has kinds, lists the registered ones too,
    /// and a patch's <c>target_type</c> lists the registered types.
    /// </summary>
    public static List<Field> FieldsOf(DefinitionType type, DomainRegistry domains)
    {
        List<Field> fields = [.. DefinitionType.FieldsFor(type)];
        int targetField = fields.FindIndex(field => field.Name == "target_type" && field.Kind is EnumKind);
        if (type == DefinitionTypes.Patch && targetField >= 0 && domains.DefinitionTypes.Count > 0)
        {
            EnumKind builtIn = (EnumKind)fields[targetField].Kind;
            fields[targetField] = fields[targetField] with { Kind = new EnumKind([.. builtIn.Values, .. domains.DefinitionTypes.Select(registered => registered.Name)]) };
        }

        IReadOnlyList<DefinitionType> kinds = KindsOf(type, domains);
        int kindField = fields.FindIndex(field => field.Name == "kind" && field.Kind is EnumKind);
        if (kinds.Count > 0 && kindField >= 0)
        {
            fields[kindField] = fields[kindField] with { Kind = new EnumKind(kinds.Select(kind => kind.Name).ToList()) };
        }

        return fields;
    }

    /// <summary>The generator steps a layer's <c>step</c> chooses among: every registered step.</summary>
    public static IReadOnlyList<DefinitionType> GeneratorSteps(DomainRegistry domains) => domains.GeneratorSteps.Select(step => step.Shape).ToList();

    internal static DefinitionType? ReadType(JsonElement root, string module, string file, string rootPath, List<ModuleDiagnostic> diagnostics, DomainRegistry domains)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("type", out JsonElement typeElement)
            || typeElement.ValueKind != JsonValueKind.String)
        {
            string message = rootPath == "$"
                ? $"A definition file must be a JSON object (or an array of definition objects) with a string \"type\" field. Types: {TypeList(domains)}."
                : $"Each entry in a definition file array must be a JSON object with a string \"type\" field. Types: {TypeList(domains)}.";
            diagnostics.Add(new ModuleDiagnostic(
                "definition.type-missing",
                message,
                module,
                file,
                Definition.CombinePath(rootPath, "$.type")));
            return null;
        }

        string typeName = typeElement.GetString()!;
        DefinitionType? type = FindType(typeName, domains);
        if (type is null)
        {
            diagnostics.Add(new ModuleDiagnostic(
                "definition.type-unknown",
                typeName is "monster" or "npc"
                    ? $"'{typeName}' is no longer a definition type: everyone is a character. Run `node scripts/convert-characters.mjs --write <module folder>` from the Tales repository; docs/migrations/one-character-definition.md says what it changes."
                    : $"'{typeName}' is not a definition type. Types: {TypeList(domains)}. Run `tales schema <type>` for a type's fields.",
                module,
                file,
                Definition.CombinePath(rootPath, "$.type")));
            return null;
        }

        return type;
    }

    /// <summary>The fields a hostile area actor had; area actors are characters now, and creatures that fight are tactics bodies.</summary>
    private static readonly string[] HostileActorFields = ["character", "count", "combat", "aggro_range", "on_defeat"];

    [GeneratedRegex(@"^\$\.actors\[\d+\]$")]
    private static partial Regex AreaActorPath();

    private static string HostileActorMessage(string field) =>
        $"Area actors don't fight, so an actor has no \"{field}\". Make the creature a body of the area's tactics definition instead: a \"bodies\" entry with \"id\", \"body\" and \"at\", its characters in \"members\" and \"on_defeat\" there (run `tales schema tactics`), with the area's clock {{ \"mode\": \"stepped\" }} to fight turn by turn, or \"real_time\".";

    private static string TypeList(DomainRegistry domains) => string.Join(", ", AllTypes(domains).Select(type => type.Name));

    private sealed class Reader(
        DefinitionType type,
        DomainRegistry domains,
        string module,
        string file,
        string rootPath,
        IReadOnlyDictionary<string, FieldOrigin>? fieldOrigins,
        IReadOnlyDictionary<string, FieldOrigin>? removedOrigins,
        IReadOnlyDictionary<string, ScriptSchemaType>? schemas,
        List<ModuleDiagnostic> diagnostics)
    {
        private readonly int _errorsBefore = diagnostics.Count;
        private readonly List<ExpressionSite> _expressions = [];
        private readonly List<ReferenceSite> _references = [];

        public Definition? Read(JsonElement root)
        {
            List<Field> fields = FieldsOf(type, domains);
            string what = $"a {type.Name}";
            string? kindName = null;
            IReadOnlyList<DefinitionType> kinds = KindsOf(type, domains);
            if (kinds.Count > 0)
            {
                if (root.TryGetProperty("kind", out JsonElement kindElement)
                    && kindElement.ValueKind == JsonValueKind.String
                    && kinds.FirstOrDefault(kind => kind.Name == kindElement.GetString()) is DefinitionType kind)
                {
                    fields.AddRange(kind.Fields);
                    what = $"a {kind.Name} {type.Name}";
                    kindName = kind.Name;
                }
            }

            ReadObject(root, fields, "$", what);
            string? id = root.TryGetProperty("id", out JsonElement idElement) && idElement.ValueKind == JsonValueKind.String
                ? idElement.GetString()
                : null;
            if (id is not null && !DefinitionIds.IsValid(id))
            {
                Error("definition.id", "$.id", $"'{id}' is not a valid definition ID. Use {DefinitionIds.FormatDescription}.");
            }

            if (diagnostics.Count == _errorsBefore && root.TryGetProperty("tags", out JsonElement tags))
            {
                int tagIndex = 0;
                foreach (JsonElement tag in tags.EnumerateArray())
                {
                    string text = tag.GetString()!;
                    if (!DefinitionIds.IsValid(text))
                    {
                        Error("definition.tag", $"$.tags[{tagIndex}]", $"'{text}' is not a valid tag. Use {DefinitionIds.FormatDescription}.");
                    }

                    tagIndex++;
                }
            }

            if (type == DefinitionTypes.Table && diagnostics.Count == _errorsBefore)
            {
                CheckTableRows(root);
            }

            JsonElement? normalizedRoot = null;
            if (type == DefinitionTypes.Data && diagnostics.Count == _errorsBefore)
            {
                normalizedRoot = CheckData(root);
            }

            if (type == DefinitionTypes.Class && diagnostics.Count == _errorsBefore)
            {
                CheckClassLevels(root);
            }

            if (type == DefinitionTypes.Advancement && diagnostics.Count == _errorsBefore && root.TryGetProperty("levels", out JsonElement thresholds))
            {
                CheckThresholds(thresholds.EnumerateArray().Select(level => level.GetInt32()).ToList(), index => $"$.levels[{index}]", "$.levels");
            }

            if (type == DefinitionTypes.Area && diagnostics.Count == _errorsBefore)
            {
                CheckArea(root);
            }

            if (type == DefinitionTypes.Campaign && diagnostics.Count == _errorsBefore)
            {
                if (root.TryGetProperty("sight_radius", out JsonElement campSightRadius) && campSightRadius.GetInt32() < 1)
                {
                    Error("campaign.sight_radius", "$.sight_radius", "Campaign sight_radius must be at least 1.");
                }

                if (root.TryGetProperty("clock", out JsonElement campClock))
                {
                    CheckClock(campClock, "campaign.clock");
                }

                if (root.TryGetProperty("options", out JsonElement campOptions) && campOptions.ValueKind == JsonValueKind.Array)
                {
                    HashSet<string> seenOpts = new(StringComparer.Ordinal);
                    int optIdx = 0;
                    foreach (JsonElement optEl in campOptions.EnumerateArray())
                    {
                        ManifestReader.ParseOption(optEl, $"$.options[{optIdx++}]", seenOpts, Error);
                    }
                }

                if (root.TryGetProperty("camera", out JsonElement campCamera) && campCamera.ValueKind == JsonValueKind.Object)
                {
                    if (campCamera.TryGetProperty("step_stride", out JsonElement strideEl) && strideEl.GetDouble() <= 0)
                    {
                        Error("campaign.camera.step_stride", "$.camera.step_stride", "step_stride must be positive.");
                    }

                    if (campCamera.TryGetProperty("turn_step_degrees", out JsonElement turnStepEl) && (turnStepEl.GetDouble() <= 0 || turnStepEl.GetDouble() > 180))
                    {
                        Error("campaign.camera.turn_step_degrees", "$.camera.turn_step_degrees", "turn_step_degrees must be between 0 (exclusive) and 180.");
                    }
                }
            }

            if (type == DefinitionTypes.Item && diagnostics.Count == _errorsBefore)
            {
                if (root.GetProperty("cost").GetDecimal() < 0)
                {
                    Error("item.cost", "$.cost", "Item cost must be at least 0; shops cannot buy or sell at a negative price.");
                }

                if (root.TryGetProperty("charges", out JsonElement charges) && charges.GetInt32() < 1)
                {
                    Error("item.charges", "$.charges", "Item charges must be at least 1.");
                }

                if (root.TryGetProperty("size", out JsonElement itemSize) && itemSize.ValueKind == JsonValueKind.Array && itemSize.GetArrayLength() == 2)
                {
                    int w = itemSize[0].GetInt32();
                    int h = itemSize[1].GetInt32();
                    if (w < 1 || w > 12 || h < 1 || h > 12)
                    {
                        Error("item.size", "$.size", $"Item size [{w}, {h}] must have width and height between 1 and 12.");
                    }
                }

                if (root.TryGetProperty("decay_chance", out JsonElement decayChance) && decayChance.GetDecimal() is < 0 or > 1)
                {
                    Error("item.decay-chance", "$.decay_chance", "decay_chance must be from 0 to 1, for example 0.25 for a 25% chance to decay on use.");
                }

                if (root.TryGetProperty("combat_use", out JsonElement combatUse))
                {
                    bool hasSpell = combatUse.TryGetProperty("spell", out _);
                    bool hasAction = combatUse.TryGetProperty("action", out _);
                    if (hasSpell == hasAction)
                    {
                        Error("item.combat-use", "$.combat_use", "combat_use needs exactly one of \"spell\" or \"action\".");
                    }
                }
            }

            if (type == DefinitionTypes.Event && diagnostics.Count == _errorsBefore && root.GetProperty("kind").GetString() == "shop")
            {
                if (root.TryGetProperty("identify_fraction", out JsonElement identifyFraction) && identifyFraction.GetDecimal() is < 0 or > 1)
                {
                    Error("event.shop.identify", "$.identify_fraction", "identify_fraction must be from 0 to 1, for example 0.5 for half the item's cost.");
                }

                if (root.TryGetProperty("uncurse_fraction", out JsonElement uncurseFraction) && uncurseFraction.GetDecimal() is < 0 or > 1)
                {
                    Error("event.shop.uncurse", "$.uncurse_fraction", "uncurse_fraction must be from 0 to 1, for example 0.5 for half the item's cost.");
                }
            }

            if (type == DefinitionTypes.Economy && diagnostics.Count == _errorsBefore && root.GetProperty("sell_fraction").GetDecimal() is < 0 or > 1)
            {
                Error("economy.sell-fraction", "$.sell_fraction", "sell_fraction must be from 0 to 1, for example 0.5 for half the item's cost.");
            }

            if (type == DefinitionTypes.Event && diagnostics.Count == _errorsBefore && root.GetProperty("kind").GetString() == "menu"
                && root.GetProperty("options").EnumerateArray().All(option => option.TryGetProperty("when", out _)))
            {
                Error("event.menu", "$.options", "Every option has a \"when\", so the menu could offer nothing and leave the party stuck. Give at least one option no \"when\".");
            }

            if (type == DefinitionTypes.Event && diagnostics.Count == _errorsBefore && root.GetProperty("kind").GetString() == "ask")
            {
                bool isScripted = root.TryGetProperty("scripted", out JsonElement scriptedEl) && scriptedEl.ValueKind == JsonValueKind.True;
                bool hasTopicTables = root.TryGetProperty("topic_tables", out JsonElement tablesEl)
                    && tablesEl.ValueKind == JsonValueKind.Array
                    && tablesEl.GetArrayLength() > 0;
                bool hasTopics = root.TryGetProperty("topics", out JsonElement topics) && topics.ValueKind == JsonValueKind.Array;
                if (!isScripted && !hasTopicTables && (!hasTopics || topics.GetArrayLength() == 0))
                {
                    Error("event.ask", "$.topics", "An ask event needs at least one topic in \"topics\", at least one entry in \"topic_tables\", or \"scripted\": true.");
                }
                else if (hasTopics)
                {
                    int ti = 0;
                    foreach (JsonElement topic in topics.EnumerateArray())
                    {
                        JsonElement keywords = topic.GetProperty("keywords");
                        if (keywords.GetArrayLength() == 0)
                        {
                            Error("event.ask", $"$.topics[{ti}].keywords", "Each ask topic needs at least one keyword.");
                        }
                        else
                        {
                            int ki = 0;
                            foreach (JsonElement kw in keywords.EnumerateArray())
                            {
                                if (string.IsNullOrWhiteSpace(kw.GetString()))
                                {
                                    Error("event.ask", $"$.topics[{ti}].keywords[{ki}]", "Ask keywords cannot be empty.");
                                }

                                ki++;
                            }
                        }

                        ti++;
                    }
                }
            }

            if (type == DefinitionTypes.Campaign && diagnostics.Count == _errorsBefore && root.TryGetProperty("step_events", out JsonElement campStepEvents))
            {
                CheckStepEvents(campStepEvents, "campaign.step-event");
            }

            if (type == DefinitionTypes.Encounter && diagnostics.Count == _errorsBefore && root.TryGetProperty("triggers", out JsonElement encTriggers))
            {
                int ti = 0;
                foreach (JsonElement trigger in encTriggers.EnumerateArray())
                {
                    string path = $"$.triggers[{ti}]";
                    JsonElement at = trigger.GetProperty("at");
                    if (at[0].GetInt32() < 0 || at[1].GetInt32() < 0)
                    {
                        Error("encounter.trigger", $"{path}.at", "Trigger coordinates must be non-negative.");
                    }

                    if (trigger.TryGetProperty("open", out JsonElement openCells))
                    {
                        int ci = 0;
                        foreach (JsonElement cell in openCells.EnumerateArray())
                        {
                            if (cell[0].GetInt32() < 0 || cell[1].GetInt32() < 0)
                            {
                                Error("encounter.trigger", $"{path}.open[{ci}]", "Opened cell coordinates must be non-negative.");
                            }

                            ci++;
                        }
                    }

                    if (!trigger.TryGetProperty("open", out _)
                        && !trigger.TryGetProperty("set", out _)
                        && !trigger.TryGetProperty("event", out _)
                        && !trigger.TryGetProperty("text", out _))
                    {
                        Error("encounter.trigger", path, "An encounter trigger needs at least one of \"open\", \"set\", \"event\", or \"text\".");
                    }

                    ti++;
                }
            }

            if (diagnostics.Count > _errorsBefore)
            {
                return null;
            }

            Definition definition = new(type, id!, module, file, normalizedRoot ?? root.Clone(), _expressions, _references, rootPath, fieldOrigins);
            foreach (DefinitionReadHook hook in domains.ReadHooks.Where(hook => hook.Type == type.Name && (hook.Kind is null || hook.Kind == kindName)))
            {
                hook.Check(definition, (path, message) => Error(hook.Rule, path, message));
            }

            return diagnostics.Count > _errorsBefore ? null : definition;
        }

        private void ReadObject(JsonElement element, IReadOnlyList<Field> fields, string path, string what)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                Error("definition.field-type", path, $"Expected {what} object, but this is {JsonFiles.Describe(element.ValueKind)}.");
                return;
            }

            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (fields.Any(field => field.Name == property.Name))
                {
                    continue;
                }

                if (type == DefinitionTypes.Area && AreaActorPath().IsMatch(path) && HostileActorFields.Contains(property.Name))
                {
                    Error("area.actor-hostile", $"{path}.{property.Name}", HostileActorMessage(property.Name));
                }
                else
                {
                    Error("definition.unknown-field", $"{path}.{property.Name}",
                        $"'{property.Name}' is not a field of {what}. Fields: {string.Join(", ", fields.Select(field => field.Name))}.");
                }
            }

            foreach (Field field in fields)
            {
                if (element.TryGetProperty(field.Name, out JsonElement value))
                {
                    ReadValue(value, field.Kind, $"{path}.{field.Name}");
                }
                else if (field.Required)
                {
                    if (path == "$"
                        && removedOrigins is not null
                        && removedOrigins.TryGetValue(field.Name, out FieldOrigin? remover)
                        && remover.AttributeErrorsToOrigin)
                    {
                        diagnostics.Add(new ModuleDiagnostic(
                            "definition.field-required",
                            $"Missing required field \"{field.Name}\": {field.Kind.Describe()}. {field.Description}",
                            remover.Module,
                            remover.File,
                            remover.FormatPath($"$.{field.Name}")));
                    }
                    else
                    {
                        Error("definition.field-required", path, $"Missing required field \"{field.Name}\": {field.Kind.Describe()}. {field.Description}");
                    }
                }
            }
        }

        private void ReadValue(JsonElement value, FieldKind kind, string path)
        {
            switch (kind)
            {
                case TextKind:
                    ExpectKind(value, JsonValueKind.String, path, kind);
                    break;
                case IntegerKind:
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out _))
                    {
                        Error("definition.field-type", path, $"Expected a whole number, but this is {Show(value)}.");
                    }

                    break;
                case NumberKind:
                    ExpectKind(value, JsonValueKind.Number, path, kind);
                    break;
                case ScalarKind:
                    if (value.ValueKind is not (JsonValueKind.Number or JsonValueKind.String or JsonValueKind.True or JsonValueKind.False))
                    {
                        Error("definition.field-type", path, $"Expected {kind.Describe()}, but this is {Show(value)}.");
                    }

                    break;
                case EnumKind enumKind:
                    if (value.ValueKind != JsonValueKind.String || !enumKind.Values.Contains(value.GetString()!))
                    {
                        Error("definition.field-value", path, $"Expected {enumKind.Describe()}, but this is {Show(value)}.");
                    }

                    break;
                case ExpressionKind expression:
                    ReadExpression(value, expression, path);
                    break;
                case ReferenceKind or StatKind or SharedIdKind:
                    if (ExpectKind(value, JsonValueKind.String, path, kind))
                    {
                        _references.Add(new ReferenceSite(path, value.GetString()!, kind, SourceModuleFor(path)));
                    }

                    break;
                case OrNullKind orNull:
                    if (value.ValueKind != JsonValueKind.Null)
                    {
                        ReadValue(value, orNull.Inner, path);
                    }

                    break;
                case TrackEntryKind:
                    ReadValue(value, value.ValueKind == JsonValueKind.Object ? TrackEntryKind.Reading : TrackEntryKind.Maximum, path);
                    break;
                case ItemEntryKind:
                    if (value.ValueKind == JsonValueKind.String)
                    {
                        _references.Add(new ReferenceSite(path, value.GetString()!, new ReferenceKind("item"), SourceModuleFor(path)));
                    }
                    else if (value.ValueKind == JsonValueKind.Object)
                    {
                        // The state's keys and value types depend on the item; reading the copy checks them.
                        foreach (JsonProperty property in value.EnumerateObject().Where(property =>
                            property.Name is not ("item" or "state" or "level" or "charges" or "count" or "identified" or "cursed")))
                        {
                            Error("definition.unknown-field", $"{path}.{property.Name}", $"'{property.Name}' is not an item entry field. Fields: item, level, charges, count, identified, cursed, state.");
                        }

                        if (!value.TryGetProperty("item", out JsonElement entryItem))
                        {
                            Error("definition.field-required", path, "An item entry needs \"item\": an item reference.");
                        }
                        else
                        {
                            ReadValue(entryItem, new ReferenceKind("item"), $"{path}.item");
                        }

                        if (value.TryGetProperty("level", out JsonElement entryLevel))
                        {
                            ReadValue(entryLevel, new IntegerKind(), $"{path}.level");
                        }

                        if (value.TryGetProperty("charges", out JsonElement entryCharges))
                        {
                            ReadValue(entryCharges, new IntegerKind(), $"{path}.charges");
                        }

                        if (value.TryGetProperty("count", out JsonElement entryCount))
                        {
                            ReadValue(entryCount, new IntegerKind(), $"{path}.count");
                        }

                        if (value.TryGetProperty("identified", out JsonElement entryIdentified))
                        {
                            ReadValue(entryIdentified, new BooleanKind(), $"{path}.identified");
                        }

                        if (value.TryGetProperty("cursed", out JsonElement entryCursed))
                        {
                            ReadValue(entryCursed, new BooleanKind(), $"{path}.cursed");
                        }

                        if (value.TryGetProperty("state", out JsonElement entryState) && entryState.ValueKind != JsonValueKind.Object)
                        {
                            Error("definition.field-type", $"{path}.state", $"Expected an object mapping the item's state keys to values, but this is {Show(entryState)}.");
                        }
                    }
                    else
                    {
                        Error("definition.field-type", path, $"Expected an item reference or {{ item, level?, charges?, count?, identified?, cursed?, state? }} object, but this is {Show(value)}.");
                    }

                    break;
                case ListKind list:
                    ReadList(value, list, path);
                    break;
                case MapKind map:
                    ReadMap(value, map, path);
                    break;
                case ObjectKind obj:
                    ReadObject(value, obj.Fields, path, "an entry");
                    break;
                case TextOrObjectKind textOrObj:
                    if (value.ValueKind == JsonValueKind.String)
                    {
                        break;
                    }

                    if (value.ValueKind == JsonValueKind.Object)
                    {
                        ReadObject(value, textOrObj.Fields, path, "an entry");
                        break;
                    }

                    Error("definition.field-type", path, $"Expected {textOrObj.Describe()}, but this is {Show(value)}.");
                    break;
                case ModifierKind modifier:
                    ReadModifier(value, modifier, path);
                    break;
                case TableRowsKind:
                    ExpectKind(value, JsonValueKind.Array, path, kind);
                    break;
                case PatchSetKind patchSet:
                    ReadPatchSet(value, patchSet, path);
                    break;
                case BooleanKind:
                    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        Error("definition.field-type", path, $"Expected true or false, but this is {Show(value)}.");
                    }

                    break;
                case MeshKitYawKind yawKind:
                    if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out _))
                    {
                        break;
                    }

                    if (value.ValueKind == JsonValueKind.String && value.GetString() == "auto")
                    {
                        break;
                    }

                    Error("definition.field-value", path, $"Expected {yawKind.Describe()}, but this is {Show(value)}.");
                    break;
                case CorridorWidthKind corridorWidth:
                    if (value.ValueKind == JsonValueKind.Array)
                    {
                        if (value.GetArrayLength() != 2
                            || value[0].ValueKind != JsonValueKind.Number || !value[0].TryGetInt32(out _)
                            || value[1].ValueKind != JsonValueKind.Number || !value[1].TryGetInt32(out _))
                        {
                            Error("definition.field-value", path, $"Expected [min, max] whole-number corridor width pair, but this is {Show(value)}.");
                        }

                        break;
                    }

                    if (value.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                    {
                        ReadExpression(value, new ExpressionKind(ExprType.Number, corridorWidth.ExpressionRoots), path);
                        break;
                    }

                    Error("definition.field-type", path, $"Expected {corridorWidth.Describe()}, but this is {Show(value)}.");
                    break;
                case SkinLayoutFieldKind skinLayout:
                    if (value.ValueKind == JsonValueKind.String)
                    {
                        string preset = value.GetString()!;
                        if (!SkinLayout.Presets.Contains(preset, StringComparer.Ordinal))
                        {
                            Error("definition.field-value", path, $"'{preset}' is not a skin layout preset; presets are {string.Join(", ", SkinLayout.Presets)}.");
                        }

                        break;
                    }

                    if (value.ValueKind == JsonValueKind.Object)
                    {
                        ReadObject(value, skinLayout.ObjectShape.Fields, path, "a layout");
                        break;
                    }

                    Error("definition.field-type", path, $"Expected {skinLayout.Describe()}, but this is {Show(value)}.");
                    break;
                case PortraitFrameFieldKind portraitFrame:
                    if (value.ValueKind == JsonValueKind.String)
                    {
                        ReadValue(value, portraitFrame.PictureKind, path);
                        break;
                    }

                    if (value.ValueKind == JsonValueKind.Object)
                    {
                        ReadObject(value, portraitFrame.NineSliceShape.Fields, path, "a portrait frame");
                        break;
                    }

                    Error("definition.field-type", path, $"Expected {portraitFrame.Describe()}, but this is {Show(value)}.");
                    break;
                case MemberSelectorKind selector:
                    if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _))
                    {
                        break;
                    }

                    if (value.ValueKind == JsonValueKind.String)
                    {
                        string text = value.GetString()!;
                        if ((selector.AllowChoose && text == "choose")
                            || (selector.AllowSelected && text == "selected")
                            || (selector.AllowParty && text == "party"))
                        {
                            break;
                        }
                    }

                    Error("definition.field-value", path, $"Expected {selector.Describe()}, but this is {Show(value)}.");
                    break;
                case OperationKind operation:
                    ReadOperation(value, operation, path);
                    break;
                case TaggedKind tagged:
                    ReadTagged(value, tagged, path);
                    break;
                case JsonObjectKind:
                    if (ExpectKind(value, JsonValueKind.Object, path, kind))
                    {
                        ScriptSchema.NormalizeUntypedJson(value, path, (at, message) => Error("definition.meta", at, message));
                    }

                    break;
                case ScriptSchemaKind:
                    ScriptSchema.Parse(value, path, (rule, at, message) => Error(rule, at, message), "definition.schema", schemas);
                    break;
                case AnyJsonKind:
                    ScriptSchema.NormalizeUntypedJson(value, path, (at, message) => Error("definition.data", at, message));
                    break;
                case UseKind:
                    ReadUse(value, path);
                    break;
                case Characters.AttitudeTowardKind:
                    // Its shape is all there is to check.
                    break;
                default:
                    throw new InvalidOperationException($"Unhandled field kind {kind}.");
            }
        }

        private void ReadOperation(JsonElement value, OperationKind kind, string path)
        {
            Roots roots = kind.Roots;
            if (!ExpectKind(value, JsonValueKind.Object, path, new OperationKind(roots)))
            {
                return;
            }

            string ops = string.Join(", ", OperationTypes.All.Select(operation => operation.Name));
            if (!value.TryGetProperty("op", out JsonElement name) || name.ValueKind != JsonValueKind.String)
            {
                Error("definition.field-required", path, $"An operation needs \"op\" naming what it does: {ops}.");
                return;
            }

            DefinitionType? operation = OperationTypes.Find(name.GetString()!);
            if (operation is null)
            {
                Error("definition.operation", $"{path}.op", $"'{name.GetString()}' is not an operation. Operations: {ops}. Run `tales schema operations` for their fields.");
                return;
            }

            if (kind.Allowed is not null && !kind.Allowed.Contains(operation.Name))
            {
                Error("definition.operation", $"{path}.op", $"This service allows only {string.Join(", ", kind.Allowed)} operations.");
                return;
            }

            bool hasExplicitItemTarget = value.TryGetProperty("place", out _)
                || value.TryGetProperty("slot", out _)
                || value.TryGetProperty("pack_index", out _)
                || value.TryGetProperty("item", out _);
            if (operation == OperationTypes.SetItemState && !roots.HasFlag(Roots.Item) && !hasExplicitItemTarget)
            {
                Error("definition.operation", $"{path}.op", "set_item_state changes an item copy, and there is none here. Use it in an item's use/each_step/each_turn/commit operations, or specify place, slot, pack_index, or item.");
                return;
            }

            if (operation == OperationTypes.TransferItem && value.TryGetProperty("place", out _) && roots.HasFlag(Roots.Combat) && !roots.HasFlag(Roots.Campaign))
            {
                Error("definition.operation", $"{path}.place", "transfer_item \"place\" addresses campaign EntityPlace handles and is not supported inside turn-based combat actions; omit \"place\" or use \"item\" in combat.");
                return;
            }

            if (kind.Allowed is not null && operation == OperationTypes.Heal && !value.TryGetProperty("track", out _))
            {
                Error("definition.field-required", $"{path}.track", "A service heal needs an explicit track; there is no combat track here.");
            }

            // Operation fields read what their surroundings allow: without a target
            // (a condition's each_turn) "to" can only be self; outside a check, no
            // check; outside a nested check, no outer. Operations targeting an item
            // copy (set_item_state, enchant_item) retain Roots.Item on their value fields.
            bool preserveItemRoot = operation == OperationTypes.SetItemState || operation == OperationTypes.EnchantItem;
            List<Field> fields = [new("op", new TextKind(), true, "The operation.")];
            foreach (Field field in operation.Fields)
            {
                fields.Add(field.Kind switch
                {
                    ExpressionKind expression => field with { Kind = expression with { Roots = roots | (preserveItemRoot ? (expression.Roots & Roots.Item) : Roots.None) } },
                    ListKind { Item: OperationKind } => field with { Kind = new ListKind(new OperationKind(roots, kind.Allowed)) },
                    MapKind { Value: ExpressionKind valueExpression } map => field with { Kind = map with { Value = valueExpression with { Roots = roots } } },
                    // A check made inside another check's outcomes can also read that one as outer.
                    MapKind { Value: ListKind { Item: OperationKind } } map => field with
                    {
                        Kind = map with { Value = new ListKind(new OperationKind(roots | Roots.Check | (roots.HasFlag(Roots.Check) ? Roots.Outer : Roots.None), kind.Allowed)) },
                    },
                    _ => field,
                });
            }

            ReadObject(value, fields, path, $"a {operation.Name} operation");
            foreach (string direction in new[] { "to", "by" })
            {
                if (!roots.HasFlag(Roots.Target) && value.TryGetProperty(direction, out JsonElement who) && who.ValueKind == JsonValueKind.String && who.GetString() == "target")
                {
                    Error("definition.field-value", $"{path}.{direction}", "There is no target here, so this can only be \"self\".");
                }
            }

            if (!roots.HasFlag(Roots.Target) && operation == OperationTypes.Check && !value.TryGetProperty("by", out _))
            {
                Error("definition.field-value", path, "There is no target here, so a check operation needs \"by\": \"self\".");
            }

            if (operation == OperationTypes.Summon
                && value.TryGetProperty("row", out JsonElement summonRow)
                && summonRow.ValueKind == JsonValueKind.Number
                && summonRow.TryGetInt32(out int summonRowValue)
                && summonRowValue < 1)
            {
                Error("definition.field-value", $"{path}.row", "A summon's row is a line on its side's board, 1 the leading line; it must be at least 1.");
            }

            if (operation == OperationTypes.Damage
                && value.TryGetProperty("damage_type", out JsonElement damageType)
                && damageType.ValueKind == JsonValueKind.String)
            {
                string typeTag = damageType.GetString()!;
                if (!DefinitionIds.IsValid(typeTag))
                {
                    Error("definition.field-value", $"{path}.damage_type", $"'{typeTag}' is not a valid damage_type. Use {DefinitionIds.FormatDescription}.");
                }
                else if (typeTag == "all")
                {
                    Error("definition.field-value", $"{path}.damage_type", "'all' is reserved for damage_type modifiers; give a damage operation a concrete type such as \"fire\" or \"physical\".");
                }
            }
        }

        private void ReadTagged(JsonElement value, TaggedKind kind, string path)
        {
            if (!ExpectKind(value, JsonValueKind.Object, path, kind))
            {
                return;
            }

            IReadOnlyList<DefinitionType> shapes = kind == GenerationTypes.LayerKind ? GeneratorSteps(domains) : kind.Shapes();
            string names = string.Join(", ", shapes.Select(shape => shape.Name));
            if (!value.TryGetProperty(kind.Tag, out JsonElement name) || name.ValueKind != JsonValueKind.String)
            {
                Error("definition.field-required", path, $"{char.ToUpperInvariant(kind.What[0])}{kind.What[1..]} needs \"{kind.Tag}\" naming what it is: {names}.");
                return;
            }

            DefinitionType? shape = shapes.FirstOrDefault(candidate => candidate.Name == name.GetString());
            if (shape is null)
            {
                Error("definition.field-value", $"{path}.{kind.Tag}", $"'{name.GetString()}' is not a {kind.Tag} of {kind.What}. Choose one of: {names}. Run `tales schema {kind.Topic}` for their fields.");
                return;
            }

            List<Field> fields = [new(kind.Tag, new TextKind(), true, "What it is."), .. kind.Common ?? [], .. shape.Fields];
            ReadObject(value, fields, path, $"a {shape.Name} {kind.Tag}");
        }

        private void ReadUse(JsonElement value, string path)
        {
            if (!ExpectKind(value, JsonValueKind.Object, path, new UseKind()))
            {
                return;
            }

            if (!value.TryGetProperty("action", out JsonElement action) || action.ValueKind != JsonValueKind.String)
            {
                Error("definition.field-required", path, "A use needs \"action\": the action it takes, for example { \"action\": \"melee_attack\", \"damage\": \"1d6\" }.");
                return;
            }

            _references.Add(new ReferenceSite($"{path}.action", action.GetString()!, new ReferenceKind("action"), SourceModuleFor($"{path}.action")));
            foreach (JsonProperty property in value.EnumerateObject())
            {
                string at = $"{path}.{property.Name}";
                switch (property.Name)
                {
                    case "action":
                        break;
                    case "name":
                        ReadValue(property.Value, new TextKind(), at);
                        break;
                    case "from_item":
                        ReadValue(property.Value, new TextKind(), at);
                        break;
                    default:
                        ReadExpression(property.Value, new ExpressionKind(ExprType.Number, Roots.Self | Roots.Target | Roots.Behavior | Roots.Spell), at);
                        break;
                }
            }
        }

        private void ReadPatchSet(JsonElement value, PatchSetKind kind, string path)
        {
            if (!ExpectKind(value, JsonValueKind.Object, path, kind))
            {
                return;
            }

            bool any = false;
            foreach (JsonProperty property in value.EnumerateObject())
            {
                any = true;
                if (property.Name is "type" or "id" or "extends")
                {
                    Error("patch.field", $"{path}.{property.Name}", $"A patch cannot change \"{property.Name}\".");
                }
            }

            if (!any)
            {
                Error("patch.set", path, "A patch \"set\" object must name at least one field to replace or remove.");
            }
        }

        private void ReadExpression(JsonElement value, ExpressionKind kind, string path)
        {
            if (kind.Never && value.ValueKind == JsonValueKind.String && value.ValueEquals("never"))
            {
                _expressions.Add(new ExpressionSite(path, "false", kind, SourceModuleFor(path)));
                return;
            }

            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False && kind.Expected is null or ExprType.Boolean)
            {
                _expressions.Add(new ExpressionSite(path, value.GetBoolean() ? "true" : "false", kind, SourceModuleFor(path)));
                return;
            }

            // A plain number is a constant expression; it saves quoting "3".
            if (value.ValueKind == JsonValueKind.Number && kind.Expected is null or ExprType.Number)
            {
                _expressions.Add(new ExpressionSite(path, value.GetRawText(), kind, SourceModuleFor(path)));
                return;
            }

            if (ExpectKind(value, JsonValueKind.String, path, kind))
            {
                _expressions.Add(new ExpressionSite(path, value.GetString()!, kind, SourceModuleFor(path)));
            }
        }

        private void ReadList(JsonElement value, ListKind list, string path)
        {
            if (!ExpectKind(value, JsonValueKind.Array, path, list))
            {
                return;
            }

            int count = value.GetArrayLength();
            if (list.Count is int expected && count != expected)
            {
                Error("definition.field-value", path, $"Expected {list.Describe()}, but it has {count} entries.");
                return;
            }

            int index = 0;
            foreach (JsonElement item in value.EnumerateArray())
            {
                ReadValue(item, list.Item, $"{path}[{index}]");
                index++;
            }
        }

        private void ReadMap(JsonElement value, MapKind map, string path)
        {
            if (!ExpectKind(value, JsonValueKind.Object, path, map))
            {
                return;
            }

            foreach (JsonProperty property in value.EnumerateObject())
            {
                string entry = $"{path}.{property.Name}";
                _references.Add(new ReferenceSite(entry, property.Name, map.Key, SourceModuleFor(entry), IsMapKey: true));
                ReadValue(property.Value, map.Value, entry);
            }
        }

        private void ReadModifier(JsonElement value, ModifierKind kind, string path)
        {
            if (!ExpectKind(value, JsonValueKind.Object, path, kind))
            {
                return;
            }

            bool hasStat = value.TryGetProperty("stat", out JsonElement stat);
            bool hasCheck = value.TryGetProperty("check", out JsonElement check);
            bool hasTrack = value.TryGetProperty("track", out JsonElement track);
            bool hasDamageType = value.TryGetProperty("damage_type", out JsonElement damageType);
            bool hasLocation = value.TryGetProperty("location", out JsonElement location);
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (property.Name is not ("stat" or "check" or "track" or "damage_type" or "location" or "value" or "multiplier" or "against"))
                {
                    Error("definition.unknown-field", $"{path}.{property.Name}", $"'{property.Name}' is not a modifier field. Fields: stat, check, track, damage_type or location, value, multiplier (for damage_type), and against (for check or damage_type).");
                }
            }

            if ((hasStat ? 1 : 0) + (hasCheck ? 1 : 0) + (hasTrack ? 1 : 0) + (hasDamageType ? 1 : 0) + (hasLocation ? 1 : 0) != 1)
            {
                Error("definition.field-required", path, "A modifier needs exactly one of \"stat\" (a stat ID), \"check\" (a check reference), \"track\" (a track whose maximum it raises), \"damage_type\" (a damage type tag or \"all\") or \"location\" (a hit location ID or \"all\").");
            }
            else if (hasStat)
            {
                ReadValue(stat, new StatKind(false), $"{path}.stat");
            }
            else if (hasCheck)
            {
                ReadValue(check, new ReferenceKind("check"), $"{path}.check");
            }
            else if (hasTrack)
            {
                ReadValue(track, new ReferenceKind("track"), $"{path}.track");
            }
            else if (hasLocation)
            {
                if (ExpectKind(location, JsonValueKind.String, $"{path}.location", new TextKind()))
                {
                    string locId = location.GetString()!;
                    if (!DefinitionIds.IsValid(locId))
                    {
                        Error("definition.field-value", $"{path}.location", $"'{locId}' is not a valid hit location ID. Use {DefinitionIds.FormatDescription} (or \"all\").");
                    }
                }
            }
            else if (ExpectKind(damageType, JsonValueKind.String, $"{path}.damage_type", new TextKind()))
            {
                string typeTag = damageType.GetString()!;
                if (!DefinitionIds.IsValid(typeTag))
                {
                    Error("definition.field-value", $"{path}.damage_type", $"'{typeTag}' is not a valid damage_type. Use {DefinitionIds.FormatDescription} (or \"all\").");
                }
            }

            if (value.TryGetProperty("against", out JsonElement against))
            {
                if (!hasCheck && !hasDamageType)
                {
                    Error("definition.field-value", $"{path}.against", "\"against\" reads the target of a check or the attacker dealing damage, so it only goes on a check or damage_type modifier; a stat or track has no target.");
                }
                else
                {
                    ReadExpression(against, new ExpressionKind(ExprType.Boolean, kind.Roots | Roots.Target), $"{path}.against");
                }
            }

            bool hasValue = value.TryGetProperty("value", out JsonElement amount);
            if (hasValue)
            {
                ReadExpression(amount, new ExpressionKind(ExprType.Number, kind.Roots), $"{path}.value");
            }

            bool hasMultiplier = value.TryGetProperty("multiplier", out JsonElement multiplier);
            if (hasMultiplier)
            {
                if (!hasDamageType)
                {
                    Error("definition.field-value", $"{path}.multiplier", "\"multiplier\" only goes on a damage_type modifier (for example 0.5 for resistance, 0 for immunity, or 2 for vulnerability).");
                }
                else
                {
                    ReadExpression(multiplier, new ExpressionKind(ExprType.Number, kind.Roots), $"{path}.multiplier");
                }
            }

            if (hasDamageType)
            {
                if (!hasValue && !hasMultiplier)
                {
                    Error("definition.field-required", path, "A damage_type modifier needs \"value\" (flat damage adjustment), \"multiplier\" (damage factor such as 0.5, 0 or 2), or both.");
                }
            }
            else if (!hasValue)
            {
                Error("definition.field-required", path, "A modifier needs \"value\": a number expression added to the stat, check roll or track maximum.");
            }
        }

        private JsonElement? CheckData(JsonElement root)
        {
            ScriptSchemaType? schema = ScriptSchema.Parse(root.GetProperty("schema"), "$.schema", (rule, at, message) => Error(rule, at, message), "definition.schema", schemas);
            if (schema is null)
            {
                return null;
            }

            bool hasRows = root.TryGetProperty("rows", out JsonElement rowsEl);
            bool hasValue = root.TryGetProperty("value", out JsonElement valueEl);
            if (hasRows == hasValue)
            {
                Error("data.payload", "$", "A data definition must declare either \"rows\" (an array of entries matching \"schema\") or \"value\" (a single value matching \"schema\"), not both.");
                return null;
            }

            List<JsonElement>? normalizedRows = null;
            JsonElement? normalizedValue = null;
            if (hasRows)
            {
                normalizedRows = [];
                int index = 0;
                foreach (JsonElement row in rowsEl.EnumerateArray())
                {
                    JsonElement? normalized = ScriptSchema.NormalizeJson(row, schema, $"$.rows[{index++}]", (at, message) => Error("data.row", at, message));
                    if (normalized is JsonElement ok)
                    {
                        normalizedRows.Add(ok);
                    }
                }
            }
            else
            {
                normalizedValue = ScriptSchema.NormalizeJson(valueEl, schema, "$.value", (at, message) => Error("data.value", at, message));
            }

            if (diagnostics.Count > _errorsBefore)
            {
                return null;
            }

            using MemoryStream buffer = new();
            using (Utf8JsonWriter writer = new(buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                writer.WriteStartObject();
                foreach (JsonProperty property in root.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    if (property.Name == "rows" && normalizedRows is not null)
                    {
                        writer.WriteStartArray();
                        foreach (JsonElement row in normalizedRows)
                        {
                            row.WriteTo(writer);
                        }

                        writer.WriteEndArray();
                    }
                    else if (property.Name == "value" && normalizedValue is JsonElement okValue)
                    {
                        okValue.WriteTo(writer);
                    }
                    else
                    {
                        property.Value.WriteTo(writer);
                    }
                }

                writer.WriteEndObject();
            }

            using JsonDocument doc = JsonDocument.Parse(buffer.ToArray());
            return doc.RootElement.Clone();
        }

        private void CheckTableRows(JsonElement root)
        {
            JsonElement keys = root.GetProperty("keys");
            string valueType = root.GetProperty("value").GetString()!;
            int keyCount = keys.GetArrayLength();
            if (keyCount == 0)
            {
                Error("definition.field-value", "$.keys", "A table needs at least one key.");
                return;
            }

            int index = 0;
            foreach (JsonElement row in root.GetProperty("rows").EnumerateArray())
            {
                string at = $"$.rows[{index}]";
                if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != keyCount + 1)
                {
                    Error("definition.table-row", at, $"Each row must be an array of {keyCount} key{(keyCount == 1 ? "" : "s")} followed by the value, like [{string.Join(", ", Enumerable.Repeat("key", keyCount))}, value].");
                    index++;
                    continue;
                }

                for (int column = 0; column < keyCount; column++)
                {
                    string keyType = keys[column].GetProperty("type").GetString()!;
                    CheckKeyCell(row[column], keyType, $"{at}[{column}]");
                }

                CheckValueCell(row[keyCount], valueType, $"{at}[{keyCount}]");
                index++;
            }
        }

        private void CheckKeyCell(JsonElement cell, string keyType, string path)
        {
            if (keyType == "text")
            {
                if (cell.ValueKind != JsonValueKind.String)
                {
                    Error("definition.table-row", path, $"This key is text, but the cell is {Show(cell)}.");
                }

                return;
            }

            if (cell.ValueKind == JsonValueKind.Number && cell.TryGetInt32(out _))
            {
                return;
            }

            if (cell.ValueKind != JsonValueKind.String || !NumberKeyRange.TryParse(cell.GetString()!, out _))
            {
                Error("definition.table-row", path, $"This key is a number: use a whole number, \"a-b\" (inclusive) or \"a+\", but the cell is {Show(cell)}.");
            }
        }

        private void CheckValueCell(JsonElement cell, string valueType, string path)
        {
            bool ok = valueType switch
            {
                "number" => cell.ValueKind == JsonValueKind.Number && cell.TryGetDecimal(out _),
                "text" => cell.ValueKind == JsonValueKind.String,
                _ => cell.ValueKind is JsonValueKind.True or JsonValueKind.False,
            };
            if (!ok)
            {
                Error("definition.table-row", path, $"Table values are {valueType} (numbers no larger than {decimal.MaxValue}), but the cell is {Show(cell)}.");
            }
        }

        private void CheckArea(JsonElement root)
        {
            string view = root.TryGetProperty("view", out JsonElement viewEl) && viewEl.ValueKind == JsonValueKind.String
                ? viewEl.GetString()!
                : "first_person";
            bool hasMap = root.TryGetProperty("map", out JsonElement mapEl);
            bool hasTilemap = root.TryGetProperty("tilemap", out JsonElement tilemapEl);
            bool hasContinuous = root.TryGetProperty("continuous", out JsonElement continuousEl);
            bool hasPlaceMesh = root.TryGetProperty("place_mesh", out _);

            Campaigns.AreaMap? map = null;
            int width = 0;
            int height = 0;

            if (hasMap)
            {
                List<string> rows = mapEl.EnumerateArray().Select(row => row.GetString()!).ToList();
                List<(int Row, int Column, string Message)> problems = [];
                map = Campaigns.AreaMap.Parse(rows, problems);
                foreach ((int row, int column, string message) in problems)
                {
                    Error("area.map", $"$.map[{row}]", $"Column {column}: {message} The map format: {Campaigns.AreaMap.FormatDescription}");
                }

                if (map is null)
                {
                    return;
                }

                width = map.Width;
                height = map.Height;
            }
            else if (hasTilemap)
            {
                if (!TryReadTilemapSize(tilemapEl, "$.tilemap", out width, out height))
                {
                    return;
                }
            }
            else if (hasContinuous)
            {
                (width, height) = Domains.ContinuousAreaConfig.GridExtentOf(continuousEl);
            }
            else if (hasPlaceMesh)
            {
                width = 32;
                height = 32;
            }
            else
            {
                Error("area.map", "$", "An area needs \"map\", \"tilemap\", \"continuous\", or \"place_mesh\".");
                return;
            }

            if (root.TryGetProperty("doors", out JsonElement doors))
            {
                HashSet<string> ids = new(StringComparer.Ordinal);
                HashSet<string> edges = new(StringComparer.Ordinal);
                int index = 0;
                foreach (JsonElement door in doors.EnumerateArray())
                {
                    string id = door.GetProperty("id").GetString()!;
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        Error("area.door", $"$.doors[{index}].id", "A door ID cannot be empty.");
                    }
                    else if (!ids.Add(id))
                    {
                        Error("area.door", $"$.doors[{index}].id", $"Door '{id}' is declared more than once.");
                    }

                    int x = door.GetProperty("at")[0].GetInt32();
                    int y = door.GetProperty("at")[1].GetInt32();
                    Campaigns.Facing facing = Enum.Parse<Campaigns.Facing>(door.GetProperty("facing").GetString()!, ignoreCase: true);
                    Campaigns.AreaEdge edge = new Campaigns.AreaEdge(x, y, facing).Canonical;
                    if (map is not null)
                    {
                        if (!map.ContainsEdge(edge.X, edge.Y, edge.Facing))
                        {
                            Error("area.door", $"$.doors[{index}].at", $"[{x}, {y}] {Campaigns.Facings.Name(facing)} is outside the map, which is {map.Width} wide and {map.Height} high.");
                        }
                        else if (map.EdgeOf(edge.X, edge.Y, edge.Facing) != Campaigns.Edge.Door)
                        {
                            Error("area.door", $"$.doors[{index}].at", $"[{x}, {y}] {Campaigns.Facings.Name(facing)} is {map.EdgeOf(edge.X, edge.Y, edge.Facing)}, not a DD door edge.");
                        }
                        else if (!edges.Add(edge.Key))
                        {
                            Error("area.door", $"$.doors[{index}].at", $"The DD edge {edge.Key} is declared more than once.");
                        }
                    }
                    else if (x < 0 || y < 0 || x >= width || y >= height)
                    {
                        Error("area.door", $"$.doors[{index}].at", $"[{x}, {y}] is outside the tilemap, which is {width} wide and {height} high.");
                    }
                    else if (!edges.Add(edge.Key))
                    {
                        Error("area.door", $"$.doors[{index}].at", $"The door edge {edge.Key} is declared more than once.");
                    }

                    bool locked = !door.TryGetProperty("locked", out JsonElement lockedValue) || lockedValue.GetBoolean();
                    bool openedByTrigger = root.TryGetProperty("triggers", out JsonElement doorTriggers)
                        && doorTriggers.EnumerateArray().Any(t => t.TryGetProperty("open", out JsonElement openEl) && openEl.GetString() == id);
                    bool hasMechanism = door.TryGetProperty("key", out _)
                        || door.TryGetProperty("pick", out _)
                        || door.TryGetProperty("force", out _)
                        || door.TryGetProperty("event", out _)
                        || door.TryGetProperty("open_when", out _)
                        || openedByTrigger;
                    if (locked && !hasMechanism)
                    {
                        Error("area.door", $"$.doors[{index}]", "A locked door needs at least one of \"key\", \"pick\", \"force\", \"event\", \"open_when\", or an area trigger with \"open\" naming this door.");
                    }

                    index++;
                }
            }

            if (root.TryGetProperty("cells", out JsonElement cells))
            {
                int index = 0;
                HashSet<(int, int)> seen = [];
                foreach (JsonElement cell in cells.EnumerateArray())
                {
                    (int x, int y) = (cell.GetProperty("at")[0].GetInt32(), cell.GetProperty("at")[1].GetInt32());
                    CheckInside(width, height, x, y, $"$.cells[{index}].at");
                    if (!seen.Add((x, y)))
                    {
                        Error("area.cell", $"$.cells[{index}].at", $"Cell [{x}, {y}] is listed more than once; put all its features in one entry.");
                    }

                    if (cell.TryGetProperty("when", out _) && !cell.TryGetProperty("event", out _))
                    {
                        Error("area.cell", $"$.cells[{index}].when", "Cell \"when\" guards a cell's \"event\"; add an \"event\" or move the guard onto \"prop.when\".");
                    }

                    if (cell.TryGetProperty("interact", out JsonElement interactEl) && interactEl.GetBoolean() && !cell.TryGetProperty("event", out _))
                    {
                        Error("area.cell", $"$.cells[{index}].interact", "Cell \"interact\": true needs an \"event\".");
                    }

                    if (cell.TryGetProperty("pit", out JsonElement pitEl))
                    {
                        if (pitEl.TryGetProperty("to_at", out _) && pitEl.TryGetProperty("to_entry", out _))
                        {
                            Error("area.pit", $"$.cells[{index}].pit", "A cell pit may set \"to_at\" or \"to_entry\", not both.");
                        }

                        if (!pitEl.TryGetProperty("to_area", out _) && pitEl.TryGetProperty("to_at", out JsonElement toAtEl))
                        {
                            CheckInside(width, height, toAtEl[0].GetInt32(), toAtEl[1].GetInt32(), $"$.cells[{index}].pit.to_at");
                        }
                    }

                    index++;
                }
            }

            if (root.TryGetProperty("sight_radius", out JsonElement areaSightRadius) && areaSightRadius.GetInt32() < 1)
            {
                Error("area.sight_radius", "$.sight_radius", "Area sight_radius must be at least 1.");
            }

            if (root.TryGetProperty("clock", out JsonElement areaClock))
            {
                CheckClock(areaClock, "area.clock");
            }

            if (root.TryGetProperty("exits", out JsonElement exits))
            {
                foreach (JsonProperty side in exits.EnumerateObject())
                {
                    if (side.Value.TryGetProperty("entry", out _)
                        && side.Value.TryGetProperty("preserve", out JsonElement preserveEl)
                        && preserveEl.GetBoolean())
                    {
                        Error("area.exit", $"$.exits.{side.Name}", "An area exit may set \"entry\" or \"preserve\": true, not both.");
                    }
                }
            }

            if (root.TryGetProperty("actors", out JsonElement actors))
            {
                int index = 0;
                HashSet<string> actorIds = new(StringComparer.Ordinal);
                foreach (JsonElement actor in actors.EnumerateArray())
                {
                    string actorId = actor.GetProperty("id").GetString()!;
                    if (!DefinitionIds.IsValid(actorId))
                    {
                        Error("area.actor", $"$.actors[{index}].id", $"'{actorId}' is not a valid actor ID. Use {DefinitionIds.FormatDescription}.");
                    }
                    else if (!actorIds.Add(actorId))
                    {
                        Error("area.actor", $"$.actors[{index}].id", $"Actor '{actorId}' is declared more than once in this area.");
                    }

                    (int ax, int ay) = (actor.GetProperty("at")[0].GetInt32(), actor.GetProperty("at")[1].GetInt32());
                    CheckInside(width, height, ax, ay, $"$.actors[{index}].at");

                    string baseMovement = actor.TryGetProperty("movement", out JsonElement moveEl) ? moveEl.GetString()! : "still";
                    bool hasEvent = actor.TryGetProperty("event", out _);
                    bool hasScene = actor.TryGetProperty("scene", out _);
                    if ((hasEvent && hasScene) || (!hasEvent && !hasScene && baseMovement != "script"))
                    {
                        Error("area.actor", $"$.actors[{index}]", "An area actor needs exactly one of \"event\" or \"scene\": what runs when the party talks to it (optional for movement: \"script\").");
                    }

                    bool hasBaseWaypoints = CheckActorMovementFields(actor, actorId, $"$.actors[{index}]", baseMovement, hasInheritedWaypoints: false, width, height);

                    if (actor.TryGetProperty("schedule", out JsonElement schedule))
                    {
                        int slotIndex = 0;
                        foreach (JsonElement slot in schedule.EnumerateArray())
                        {
                            string slotPath = $"$.actors[{index}].schedule[{slotIndex}]";
                            if (slot.TryGetProperty("event", out _) && slot.TryGetProperty("scene", out _))
                            {
                                Error("area.actor", slotPath, $"Schedule slot {slotIndex} on actor '{actorId}' cannot set both \"event\" and \"scene\"; give at most one.");
                            }

                            bool hasTargetArea = slot.TryGetProperty("area", out _);
                            if (!hasTargetArea && slot.TryGetProperty("at", out JsonElement slotAt))
                            {
                                CheckInside(width, height, slotAt[0].GetInt32(), slotAt[1].GetInt32(), $"{slotPath}.at");
                            }

                            string slotMovement = slot.TryGetProperty("movement", out JsonElement slotMoveEl) ? slotMoveEl.GetString()! : baseMovement;
                            CheckActorMovementFields(slot, actorId, slotPath, slotMovement, hasBaseWaypoints, width, height, checkBounds: !hasTargetArea);
                            slotIndex++;
                        }
                    }

                    index++;
                }
            }

            if (root.TryGetProperty("step_events", out JsonElement areaStepEvents))
            {
                CheckStepEvents(areaStepEvents, "area.step-event");
            }

            HashSet<string> namedEdgeIds = new(StringComparer.Ordinal);
            if (root.TryGetProperty("doors", out JsonElement areaDoorsForEdges))
            {
                foreach (JsonElement d in areaDoorsForEdges.EnumerateArray())
                {
                    if (d.TryGetProperty("id", out JsonElement dId) && dId.ValueKind == JsonValueKind.String)
                    {
                        namedEdgeIds.Add(dId.GetString()!);
                    }
                }
            }

            if (root.TryGetProperty("edges", out JsonElement areaEdges))
            {
                int ei = 0;
                HashSet<string> edgeIds = new(StringComparer.Ordinal);
                foreach (JsonElement edgeEntry in areaEdges.EnumerateArray())
                {
                    string edgeId = edgeEntry.GetProperty("id").GetString()!;
                    if (!DefinitionIds.IsValid(edgeId))
                    {
                        Error("area.edge", $"$.edges[{ei}].id", $"'{edgeId}' is not a valid edge ID. Use {DefinitionIds.FormatDescription}.");
                    }
                    else if (!edgeIds.Add(edgeId))
                    {
                        Error("area.edge", $"$.edges[{ei}].id", $"Edge '{edgeId}' is declared more than once in this area.");
                    }
                    else
                    {
                        namedEdgeIds.Add(edgeId);
                    }

                    JsonElement at = edgeEntry.GetProperty("at");
                    CheckInside(width, height, at[0].GetInt32(), at[1].GetInt32(), $"$.edges[{ei}].at");
                    ei++;
                }
            }

            void CheckEdgeRewrites(JsonElement list, string listPath)
            {
                int ri = 0;
                foreach (JsonElement entry in list.EnumerateArray())
                {
                    string entryPath = $"{listPath}[{ri}]";
                    bool hasId = entry.TryGetProperty("id", out JsonElement idEl) && !string.IsNullOrWhiteSpace(idEl.GetString());
                    bool hasAt = entry.TryGetProperty("at", out JsonElement atEl);
                    bool hasFacing = entry.TryGetProperty("facing", out _);
                    if (hasId && (hasAt || hasFacing))
                    {
                        Error("area.trigger", entryPath, "Specify either \"id\" or \"at\" + \"facing\", not both.");
                    }
                    else if (!hasId && (!hasAt || !hasFacing))
                    {
                        Error("area.trigger", entryPath, "An edge rewrite needs either \"id\" (a named edge or door) or both \"at\" and \"facing\".");
                    }
                    else if (hasId && !namedEdgeIds.Contains(idEl.GetString()!))
                    {
                        Error("area.trigger", $"{entryPath}.id", $"Edge or door '{idEl.GetString()}' is not declared in this area's \"edges\" or \"doors\".");
                    }
                    else if (hasAt)
                    {
                        CheckInside(width, height, atEl[0].GetInt32(), atEl[1].GetInt32(), $"{entryPath}.at");
                    }

                    bool hasEdge = entry.TryGetProperty("edge", out _);
                    bool toggle = entry.TryGetProperty("toggle", out JsonElement toggleEl) && toggleEl.GetBoolean();
                    if (!hasEdge && !toggle)
                    {
                        Error("area.trigger", entryPath, "An edge rewrite needs \"edge\" or \"toggle\": true.");
                    }

                    ri++;
                }
            }

            if (root.TryGetProperty("triggers", out JsonElement areaTriggers))
            {
                int ti = 0;
                foreach (JsonElement trigger in areaTriggers.EnumerateArray())
                {
                    string path = $"$.triggers[{ti}]";
                    JsonElement at = trigger.GetProperty("at");
                    CheckInside(width, height, at[0].GetInt32(), at[1].GetInt32(), $"{path}.at");

                    if (trigger.TryGetProperty("open_cells", out JsonElement openCells))
                    {
                        int ci = 0;
                        foreach (JsonElement cell in openCells.EnumerateArray())
                        {
                            CheckInside(width, height, cell[0].GetInt32(), cell[1].GetInt32(), $"{path}.open_cells[{ci}]");
                            ci++;
                        }
                    }

                    if (trigger.TryGetProperty("close_cells", out JsonElement closeCells))
                    {
                        int ci = 0;
                        foreach (JsonElement cell in closeCells.EnumerateArray())
                        {
                            CheckInside(width, height, cell[0].GetInt32(), cell[1].GetInt32(), $"{path}.close_cells[{ci}]");
                            ci++;
                        }
                    }

                    if (trigger.TryGetProperty("toggle_cells", out JsonElement toggleCells))
                    {
                        int ci = 0;
                        foreach (JsonElement cell in toggleCells.EnumerateArray())
                        {
                            CheckInside(width, height, cell[0].GetInt32(), cell[1].GetInt32(), $"{path}.toggle_cells[{ci}]");
                            ci++;
                        }
                    }

                    if (trigger.TryGetProperty("set_walls", out JsonElement triggerSetWalls))
                    {
                        CheckEdgeRewrites(triggerSetWalls, $"{path}.set_walls");
                    }

                    bool isWeighted = trigger.TryGetProperty("weight_triggered", out JsonElement weightEl) && weightEl.GetBoolean();
                    bool isInteract = trigger.TryGetProperty("interact", out JsonElement trigInteractEl) && trigInteractEl.GetBoolean();
                    if (isWeighted && isInteract)
                    {
                        Error("area.trigger", path, "An area trigger cannot set both \"weight_triggered\": true and \"interact\": true.");
                    }

                    if (trigger.TryGetProperty("consume_item", out JsonElement consumeEl) && consumeEl.GetBoolean() && !trigger.TryGetProperty("requires_item", out _))
                    {
                        Error("area.trigger", $"{path}.consume_item", "\"consume_item\": true requires \"requires_item\".");
                    }

                    if (trigger.TryGetProperty("on_release", out JsonElement onReleaseEl))
                    {
                        if (!isWeighted)
                        {
                            Error("area.trigger", $"{path}.on_release", "\"on_release\" is only valid when \"weight_triggered\" is true.");
                        }

                        if (onReleaseEl.TryGetProperty("open_cells", out JsonElement relOpen))
                        {
                            int ci = 0;
                            foreach (JsonElement cell in relOpen.EnumerateArray())
                            {
                                CheckInside(width, height, cell[0].GetInt32(), cell[1].GetInt32(), $"{path}.on_release.open_cells[{ci}]");
                                ci++;
                            }
                        }

                        if (onReleaseEl.TryGetProperty("close_cells", out JsonElement relClose))
                        {
                            int ci = 0;
                            foreach (JsonElement cell in relClose.EnumerateArray())
                            {
                                CheckInside(width, height, cell[0].GetInt32(), cell[1].GetInt32(), $"{path}.on_release.close_cells[{ci}]");
                                ci++;
                            }
                        }

                        if (onReleaseEl.TryGetProperty("toggle_cells", out JsonElement relToggle))
                        {
                            int ci = 0;
                            foreach (JsonElement cell in relToggle.EnumerateArray())
                            {
                                CheckInside(width, height, cell[0].GetInt32(), cell[1].GetInt32(), $"{path}.on_release.toggle_cells[{ci}]");
                                ci++;
                            }
                        }

                        if (onReleaseEl.TryGetProperty("set_walls", out JsonElement relSetWalls))
                        {
                            CheckEdgeRewrites(relSetWalls, $"{path}.on_release.set_walls");
                        }
                    }

                    if (!trigger.TryGetProperty("open", out _)
                        && !trigger.TryGetProperty("open_cells", out _)
                        && !trigger.TryGetProperty("close_cells", out _)
                        && !trigger.TryGetProperty("toggle_cells", out _)
                        && !trigger.TryGetProperty("set_walls", out _)
                        && !trigger.TryGetProperty("set_tiles", out _)
                        && !trigger.TryGetProperty("set", out _)
                        && !trigger.TryGetProperty("event", out _)
                        && !trigger.TryGetProperty("text", out _))
                    {
                        Error("area.trigger", path, "An area trigger needs at least one of \"open\", \"open_cells\", \"close_cells\", \"toggle_cells\", \"set_walls\", \"set_tiles\", \"set\", \"event\", or \"text\".");
                    }

                    ti++;
                }
            }

            if (root.TryGetProperty("floor_items", out JsonElement floorItems))
            {
                int fi = 0;
                foreach (JsonElement stack in floorItems.EnumerateArray())
                {
                    string path = $"$.floor_items[{fi}]";
                    JsonElement at = stack.GetProperty("at");
                    CheckInside(width, height, at[0].GetInt32(), at[1].GetInt32(), $"{path}.at");
                    if (stack.TryGetProperty("count", out JsonElement countEl) && countEl.GetInt32() < 1)
                    {
                        Error("area.floor_items", $"{path}.count", "Floor item stack count must be at least 1.");
                    }

                    fi++;
                }
            }

            if (root.TryGetProperty("wandering", out JsonElement wandering))
            {
                CheckWanderingPolicy(wandering, "$.wandering");
                if (wandering.TryGetProperty("zones", out JsonElement zones))
                {
                    foreach (JsonProperty zone in zones.EnumerateObject())
                    {
                        CheckWanderingPolicy(zone.Value, $"$.wandering.zones.{zone.Name}");
                    }
                }
            }

            foreach (JsonProperty entry in root.GetProperty("entries").EnumerateObject())
            {
                if (entry.Name.Trim().Length == 0)
                {
                    Error("area.entry", "$.entries", "Entry names can't be empty; name each entry, for example \"gate\".");
                    continue;
                }

                JsonElement at = entry.Value.GetProperty("at");
                CheckInside(width, height, at[0].GetInt32(), at[1].GetInt32(), $"$.entries.{entry.Name}.at");
            }
        }

        private void CheckClock(JsonElement clock, string rule)
        {
            if (clock.TryGetProperty("step_ms", out JsonElement stepMs) && stepMs.GetInt32() < 1)
            {
                Error(rule, "$.clock.step_ms", "Clock step_ms must be at least 1 ms.");
            }

            if (clock.TryGetProperty("minutes_per_step", out JsonElement minutes) && minutes.GetDecimal() < 0)
            {
                Error(rule, "$.clock.minutes_per_step", "Clock minutes_per_step must be at least 0.");
            }

            if (clock.TryGetProperty("superhot_action_ms", out JsonElement actionMs) && actionMs.GetInt32() < 0)
            {
                Error(rule, "$.clock.superhot_action_ms", "Clock superhot_action_ms must be at least 0 ms.");
            }
        }

        private bool CheckActorMovementFields(
            JsonElement container,
            string actorId,
            string path,
            string effectiveMovement,
            bool hasInheritedWaypoints,
            int width,
            int height,
            bool checkBounds = true)
        {
            if (container.TryGetProperty("radius", out JsonElement radiusEl) && radiusEl.GetInt32() < 0)
            {
                Error("area.actor", $"{path}.radius", $"Actor '{actorId}' wander radius must be at least 0.");
            }

            if (container.TryGetProperty("chase_range", out JsonElement rangeEl) && rangeEl.GetInt32() < 1)
            {
                Error("area.actor", $"{path}.chase_range", $"Actor '{actorId}' chase_range must be at least 1.");
            }

            bool hasLocalWaypoints = false;
            if (container.TryGetProperty("waypoints", out JsonElement waypoints))
            {
                int count = waypoints.GetArrayLength();
                if (count == 0)
                {
                    Error("area.actor", $"{path}.waypoints", $"Actor '{actorId}' waypoints list cannot be empty.");
                }
                else
                {
                    hasLocalWaypoints = true;
                    if (checkBounds)
                    {
                        for (int wpIdx = 0; wpIdx < count; wpIdx++)
                        {
                            JsonElement pt = waypoints[wpIdx];
                            CheckInside(width, height, pt[0].GetInt32(), pt[1].GetInt32(), $"{path}.waypoints[{wpIdx}]");
                        }
                    }
                }
            }

            if (effectiveMovement == "patrol" && !hasLocalWaypoints && !hasInheritedWaypoints)
            {
                Error("area.actor", $"{path}.waypoints", $"Actor '{actorId}' uses movement \"patrol\" and needs at least one waypoint in \"waypoints\".");
            }

            return hasLocalWaypoints;
        }

        private void CheckStepEvents(JsonElement stepEvents, string rule)
        {
            int index = 0;
            foreach (JsonElement entry in stepEvents.EnumerateArray())
            {
                if (entry.GetProperty("every").GetInt32() < 1)
                {
                    Error(rule, $"$.step_events[{index}].every", "step_events \"every\" must be a positive whole number of steps.");
                }

                index++;
            }
        }

        private void CheckWanderingPolicy(JsonElement policy, string path)
        {
            if (policy.TryGetProperty("chance", out JsonElement chance) && chance.GetDecimal() is < 0 or > 1)
            {
                Error("area.wandering", $"{path}.chance", "Wandering chance must be from 0 to 1, for example 0.08 for an 8% chance per step.");
            }

            if (policy.TryGetProperty("every", out JsonElement every) && every.GetInt32() < 1)
            {
                Error("area.wandering", $"{path}.every", "Wandering every must be a positive whole number of steps.");
            }

            if (policy.TryGetProperty("encounters", out JsonElement encounters))
            {
                if (encounters.GetArrayLength() == 0)
                {
                    Error("area.wandering", $"{path}.encounters", "Wandering encounters must list at least one encounter entry, or omit encounters.");
                }

                for (int index = 0; index < encounters.GetArrayLength(); index++)
                {
                    if (encounters[index].TryGetProperty("weight", out JsonElement weight) && weight.GetInt32() < 1)
                    {
                        Error("area.wandering", $"{path}.encounters[{index}].weight", "Wandering encounter weight must be a positive whole number.");
                    }
                }
            }
        }

        private bool TryReadTilemapSize(JsonElement tilemap, string path, out int width, out int height)
        {
            width = 0;
            height = 0;
            bool hasLayers = tilemap.TryGetProperty("layers", out JsonElement layers);
            bool hasLayersFile = tilemap.TryGetProperty("layers_file", out JsonElement layersFileEl);
            if (hasLayers && hasLayersFile)
            {
                Error("tilemap.layers", path, "Give either \"layers\" or \"layers_file\", not both.");
                return false;
            }

            if (!hasLayers && !hasLayersFile)
            {
                Error("tilemap.layers", path, "A tilemap needs either \"layers\" or \"layers_file\".");
                return false;
            }

            if (hasLayersFile)
            {
                string relPath = layersFileEl.GetString()!;
                if (relPath.Split('/').Any(part => part is "" or "." or "..") || relPath.Contains('\\', StringComparison.Ordinal))
                {
                    Error("tilemap.layers_file", $"{path}.layers_file", $"'{relPath}' must be a clean relative path with forward slashes.");
                    return false;
                }

                if (tilemap.TryGetProperty("size", out JsonElement sizeEl))
                {
                    width = sizeEl[0].GetInt32();
                    height = sizeEl[1].GetInt32();
                    if (width < 1 || height < 1)
                    {
                        Error("tilemap.size", $"{path}.size", "Tilemap size must be positive [width, height].");
                        return false;
                    }

                    return true;
                }

                return false;
            }

            if (layers.GetArrayLength() == 0)
            {
                Error("tilemap.layers", $"{path}.layers", "A tilemap needs at least one layer of rows.");
                return false;
            }

            JsonElement firstLayer = layers[0];
            height = firstLayer.GetArrayLength();
            if (height == 0)
            {
                Error("tilemap.layers", $"{path}.layers[0]", "A tilemap layer needs at least one row.");
                return false;
            }

            width = firstLayer[0].GetString()!.Length;
            if (width == 0)
            {
                Error("tilemap.layers", $"{path}.layers[0][0]", "A tilemap row cannot be empty.");
                return false;
            }

            bool ok = true;
            for (int layerIndex = 0; layerIndex < layers.GetArrayLength(); layerIndex++)
            {
                JsonElement layer = layers[layerIndex];
                if (layer.GetArrayLength() != height)
                {
                    Error("tilemap.layers", $"{path}.layers[{layerIndex}]", $"Layer {layerIndex} has {layer.GetArrayLength()} rows, but layer 0 has {height}.");
                    ok = false;
                    continue;
                }

                for (int rowIndex = 0; rowIndex < height; rowIndex++)
                {
                    string rowText = layer[rowIndex].GetString()!;
                    if (rowText.Length != width)
                    {
                        Error("tilemap.layers", $"{path}.layers[{layerIndex}][{rowIndex}]", $"Row {rowIndex} is {rowText.Length} characters wide, but row 0 is {width}.");
                        ok = false;
                    }
                }
            }

            return ok;
        }

        private void CheckInside(int width, int height, int x, int y, string path)
        {
            if (x < 0 || y < 0 || x >= width || y >= height)
            {
                Error("area.cell", path, $"[{x}, {y}] is outside the map, which is {width} wide and {height} high (x 0 to {width - 1}, y 0 to {height - 1}).");
            }
        }

        private void CheckClassLevels(JsonElement root)
        {
            JsonElement levels = root.GetProperty("levels");
            if (levels.GetArrayLength() == 0)
            {
                Error("definition.field-value", "$.levels", "A class needs at least one level.");
                return;
            }

            // Classes leave xp out when the advancement counts experience by character; the rule set checks which applies.
            if (levels.EnumerateArray().All(level => level.TryGetProperty("xp", out _)))
            {
                CheckThresholds(levels.EnumerateArray().Select(level => level.GetProperty("xp").GetInt32()).ToList(), index => $"$.levels[{index}].xp", "$.levels");
            }

            if (root.TryGetProperty("spell_slots", out JsonElement slots) && slots.GetArrayLength() != levels.GetArrayLength())
            {
                Error("definition.field-value", "$.spell_slots",
                    $"spell_slots needs one entry per level ({levels.GetArrayLength()}), but it has {slots.GetArrayLength()}. Use [] for levels without spells.");
            }
        }

        /// <summary>Experience for each level: at least one, the first 0, each more than the one before.</summary>
        private void CheckThresholds(List<int> thresholds, Func<int, string> path, string listPath)
        {
            if (thresholds.Count == 0)
            {
                Error("definition.field-value", listPath, "Give at least the first level, which needs 0 experience.");
                return;
            }

            for (int index = 0; index < thresholds.Count; index++)
            {
                if (index == 0 && thresholds[0] != 0)
                {
                    Error("definition.field-value", path(0), "The first level must need 0 experience.");
                }
                else if (index > 0 && thresholds[index] <= thresholds[index - 1])
                {
                    Error("definition.field-value", path(index), $"Experience must rise with each level, but {thresholds[index]} is not more than {thresholds[index - 1]}.");
                }
            }
        }

        private bool ExpectKind(JsonElement value, JsonValueKind expected, string path, FieldKind kind)
        {
            if (value.ValueKind == expected)
            {
                return true;
            }

            Error("definition.field-type", path, $"Expected {kind.Describe()}, but this is {Show(value)}.");
            return false;
        }

        private static string Show(JsonElement value)
        {
            string raw = value.GetRawText();
            return raw.Length <= 40
                ? $"{JsonFiles.Describe(value.ValueKind)} ({raw})"
                : JsonFiles.Describe(value.ValueKind);
        }

        private string? SourceModuleFor(string path)
        {
            if (Definition.FindOrigin(fieldOrigins, path) is FieldOrigin origin && origin.Module != module)
            {
                return origin.Module;
            }

            return null;
        }

        private void Error(string rule, string path, string message)
        {
            if (Definition.FindOrigin(fieldOrigins, path) is FieldOrigin origin && origin.AttributeErrorsToOrigin)
            {
                diagnostics.Add(new ModuleDiagnostic(rule, message, origin.Module, origin.File, origin.FormatPath(path)));
                return;
            }

            diagnostics.Add(new ModuleDiagnostic(rule, message, module, file, Definition.CombinePath(rootPath, path)));
        }
    }
}

/// <summary>A number table key: a single value, an inclusive range or an open-ended "a+".</summary>
public readonly record struct NumberKeyRange(int Low, int High)
{
    public bool Contains(decimal value) => value >= Low && value <= High && value == decimal.Truncate(value);

    public bool Overlaps(NumberKeyRange other) => Low <= other.High && other.Low <= High;

    public override string ToString()
    {
        if (High == int.MaxValue)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{Low}+");
        }

        return Low == High
            ? Low.ToString(CultureInfo.InvariantCulture)
            : string.Create(CultureInfo.InvariantCulture, $"{Low}-{High}");
    }

    public static bool TryParse(string text, out NumberKeyRange range)
    {
        range = default;
        if (text.EndsWith('+') && TryInt(text[..^1], out int low))
        {
            range = new NumberKeyRange(low, int.MaxValue);
            return true;
        }

        // The separator is the first '-' after the first character, so "-3" and "-5--3" work.
        int dash = text.IndexOf('-', 1);
        if (dash > 0 && TryInt(text[..dash], out int from) && TryInt(text[(dash + 1)..], out int to) && from <= to)
        {
            range = new NumberKeyRange(from, to);
            return true;
        }

        if (dash < 0 && TryInt(text, out int single))
        {
            range = new NumberKeyRange(single, single);
            return true;
        }

        return false;
    }

    public static NumberKeyRange FromCell(JsonElement cell)
    {
        if (cell.ValueKind == JsonValueKind.Number)
        {
            int value = cell.GetInt32();
            return new NumberKeyRange(value, value);
        }

        TryParse(cell.GetString()!, out NumberKeyRange range);
        return range;
    }

    private static bool TryInt(string text, out int value)
    {
        return int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }
}
