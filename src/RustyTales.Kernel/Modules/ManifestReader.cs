using System.Text.Json;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Scripts;

namespace RustyTales.Kernel.Modules;

/// <summary>Reads and checks one module's <c>module.json</c>.</summary>
public static class ManifestReader
{
    public const string FileName = "module.json";

    /// <summary>
    /// The module's authoring folder: what made the module (prompts, generator
    /// scripts, source paintings, rig workspaces) but that no definition loads
    /// and no asset points at.
    /// </summary>
    public const string SourceDirectory = "source";
    public const int CurrentFormat = 1;

    /// <summary>Every manifest field and what it accepts, in file order.</summary>
    public static IReadOnlyList<(string Name, string Description)> Fields { get; } =
    [
        ("format", $"number: the manifest format, currently {CurrentFormat}"),
        ("id", $"string: {ModuleIds.FormatDescription}"),
        ("kind", $"string: one of {string.Join(", ", ModuleKinds.Names)}"),
        ("version", $"string: {ModuleVersion.FormatDescription}"),
        ("title", "string: a non-empty display title"),
        ("requires", "array of { \"id\": <module id>, \"version\": <version range>, \"releases\": <optional release source> }; may be empty"),
        ("provenance", "string: where the content comes from and under which license, for example \"Original content.\""),
        ("releases", $"optional string: where this module's releases are published, {ReleaseSource.FormatDescription}"),
        ("native", $"optional object: the C# domain in the module's native/ folder that a Tales build bakes in, {ModuleNative.FormatDescription}"),
        ("schemas", "optional object: reusable local script/data schema names mapped to schema types; references use { \"ref\": \"Name\" }"),
        ("scripts", $"optional object: the module's TypeScript and the state it keeps, {ModuleScripts.FormatDescription}"),
        ("options", "optional array of declarative player options surfaced under the Options menu's Modules tab ({ \"id\", \"label\", \"kind\": \"toggle\"|\"select\"|\"range\", \"default\", ... })"),
        ("tales", $"optional string: minimum Rusty Tales version required by this module, {ModuleVersion.FormatDescription}"),
    ];

    /// <summary>Fields a manifest may leave out.</summary>
    public static IReadOnlyList<string> OptionalFields { get; } = ["releases", "native", "schemas", "scripts", "options", "tales"];

    private static readonly string[] RequirementFields = ["id", "version", "releases"];

    private static readonly string[] NativeFields = ["domain", "game", "sdk"];

    private static readonly string[] ScriptsFields = ["files", "state", "exports", "behaviors", "character_data", "simulations"];

    private static readonly string[] BehaviorFields = ["description", "owners", "config", "state"];
    private static readonly string[] SimulationFields = ["state", "message", "description"];

    private static readonly string[] StateObjectFields = ["type", "default"];

    private static readonly string[] ScriptStateObjectFields = ["type", "default", "private"];

    private static readonly string[] ExportsFields = ["queries", "actions", "events"];

    private static readonly string[] ExportQueryFields = ["description", "params", "returns"];

    private static readonly string[] ExportActionFields = ["description", "params"];

    private static readonly string[] ExportEventFields = ["description", "payload"];

    private static readonly string[] OptionFields = ["id", "label", "description", "kind", "default", "min", "max", "step", "choices", "command", "script_state", "variable"];

    /// <summary>
    /// Reads <c>module.json</c> from <paramref name="moduleDirectory"/>. Every
    /// problem is added to <paramref name="diagnostics"/>; the manifest is
    /// returned only when there were none.
    /// </summary>
    public static ModuleManifest? Read(string moduleDirectory, List<ModuleDiagnostic> diagnostics)
    {
        DirectoryModuleSource source = new(moduleDirectory);
        if (!Directory.Exists(source.Directory))
        {
            diagnostics.Add(new ModuleDiagnostic(
                "module.not-found",
                $"There is no directory at {source.Directory}. Pass the path of a module directory (the one containing {FileName}).",
                File: source.Directory));
            return null;
        }

        return Read(source, diagnostics);
    }

    /// <summary>Reads <c>module.json</c> from a module source; see <see cref="Read(string, List{ModuleDiagnostic})"/>.</summary>
    public static ModuleManifest? Read(ModuleSource source, List<ModuleDiagnostic> diagnostics)
    {
        if (!source.Contains(FileName))
        {
            diagnostics.Add(new ModuleDiagnostic(
                "manifest.missing",
                $"{source.Location} has no {FileName}. Create one with `tales module new <kind> <id>`.",
                File: source.ManifestPath));
            return null;
        }

        using JsonDocument? document = JsonFiles.Parse(source, FileName, null, diagnostics);
        if (document is null)
        {
            return null;
        }

        return new Reader(source, diagnostics).Read(document.RootElement);
    }

    private sealed class Reader(ModuleSource source, List<ModuleDiagnostic> diagnostics)
    {
        private readonly int _errorsBefore = diagnostics.Count;
        private string? _module;
        private IReadOnlyDictionary<string, ScriptSchemaType> _schemas = new Dictionary<string, ScriptSchemaType>();

        public ModuleManifest? Read(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object)
            {
                Error("manifest.type", "$", $"{FileName} must contain a JSON object, but it contains {JsonFiles.Describe(root.ValueKind)}.");
                return null;
            }

            // Read the ID first so every later diagnostic can name the module.
            string? id = ReadString(root, "id");
            if (id is not null && ModuleIds.IsValid(id))
            {
                _module = id;
            }

            CheckUnknownFields(root);
            int? format = ReadFormat(root);
            id = CheckId(id);
            ModuleKind? kind = ReadKind(root);
            ModuleVersion? version = ReadVersion(root);
            string? title = ReadNonEmpty(root, "title");
            List<ModuleRequirement> requires = ReadRequires(root, id);
            string? provenance = ReadNonEmpty(root, "provenance");
            ReleaseSource? releases = root.TryGetProperty("releases", out JsonElement releasesValue)
                ? ReadReleases(releasesValue, "$.releases")
                : null;
            ModuleNative? native = root.TryGetProperty("native", out JsonElement nativeValue)
                ? ReadNative(nativeValue)
                : null;
            if (root.TryGetProperty("schemas", out JsonElement schemasValue))
            {
                _schemas = ScriptSchema.ParseDeclarations(schemasValue, "$.schemas", Error);
            }

            ModuleScripts? scripts = root.TryGetProperty("scripts", out JsonElement scriptsValue)
                ? ReadScripts(scriptsValue)
                : null;
            IReadOnlyList<ModuleOption>? options = root.TryGetProperty("options", out JsonElement optionsValue)
                ? ReadOptions(optionsValue)
                : null;
            ModuleVersion? tales = root.TryGetProperty("tales", out JsonElement talesValue)
                ? ReadTalesVersion(talesValue)
                : null;

            if (diagnostics.Count > _errorsBefore)
            {
                return null;
            }

            return new ModuleManifest(source, format!.Value, id!, kind!.Value, version!.Value, title!, requires, provenance!, releases, native, scripts, options, tales, _schemas);
        }

        private void CheckUnknownFields(JsonElement root)
        {
            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (!Fields.Any(field => field.Name == property.Name))
                {
                    Error(
                        "manifest.unknown-field",
                        $"$.{property.Name}",
                        $"'{property.Name}' is not a manifest field. Fields are: {string.Join(", ", Fields.Select(field => field.Name))}.");
                }
            }
        }

        private int? ReadFormat(JsonElement root)
        {
            if (!TryGetField(root, "format", JsonValueKind.Number, out JsonElement value))
            {
                return null;
            }

            if (!value.TryGetInt32(out int format) || format != CurrentFormat)
            {
                Error("manifest.format", "$.format", $"Format {value.GetRawText()} is not supported. Use \"format\": {CurrentFormat}.");
                return null;
            }

            return format;
        }

        private string? CheckId(string? id)
        {
            if (id is null)
            {
                return null;
            }

            if (!ModuleIds.IsValid(id))
            {
                Error("manifest.id", "$.id", $"'{id}' is not a valid module ID. Use {ModuleIds.FormatDescription}.");
                return null;
            }

            return id;
        }

        private ModuleKind? ReadKind(JsonElement root)
        {
            string? text = ReadString(root, "kind");
            if (text is null)
            {
                return null;
            }

            if (!ModuleKinds.TryParse(text, out ModuleKind kind))
            {
                Error("manifest.kind", "$.kind", $"'{text}' is not a module kind. Use one of {string.Join(", ", ModuleKinds.Names)}.");
                return null;
            }

            return kind;
        }

        private ModuleVersion? ReadVersion(JsonElement root)
        {
            string? text = ReadString(root, "version");
            if (text is null)
            {
                return null;
            }

            if (!ModuleVersion.TryParse(text, out ModuleVersion version))
            {
                Error("manifest.version", "$.version", $"'{text}' is not a module version. Use {ModuleVersion.FormatDescription}.");
                return null;
            }

            return version;
        }

        private ModuleVersion? ReadTalesVersion(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.String)
            {
                Error("manifest.field-type", "$.tales", $"\"tales\" must be a string ({ModuleVersion.FormatDescription}), but it is {JsonFiles.Describe(value.ValueKind)}.");
                return null;
            }

            string text = value.GetString()!;
            if (!ModuleVersion.TryParse(text, out ModuleVersion version))
            {
                Error("manifest.tales", "$.tales", $"'{text}' is not a Rusty Tales version. Use {ModuleVersion.FormatDescription}.");
                return null;
            }

            return version;
        }

        private List<ModuleRequirement> ReadRequires(JsonElement root, string? ownId)
        {
            List<ModuleRequirement> requires = [];
            if (!TryGetField(root, "requires", JsonValueKind.Array, out JsonElement array))
            {
                return requires;
            }

            int index = 0;
            foreach (JsonElement entry in array.EnumerateArray())
            {
                ModuleRequirement? requirement = ReadRequirement(entry, index, ownId, requires);
                if (requirement is not null)
                {
                    requires.Add(requirement);
                }

                index++;
            }

            return requires;
        }

        private ModuleRequirement? ReadRequirement(JsonElement entry, int index, string? ownId, List<ModuleRequirement> earlier)
        {
            string at = $"$.requires[{index}]";
            if (entry.ValueKind != JsonValueKind.Object)
            {
                Error("manifest.field-type", at, $"Each requires entry must be an object like {{ \"id\": \"classic\", \"version\": \"^0.1.0\" }}, but this is {JsonFiles.Describe(entry.ValueKind)}.");
                return null;
            }

            foreach (JsonProperty property in entry.EnumerateObject())
            {
                if (!RequirementFields.Contains(property.Name))
                {
                    Error("manifest.unknown-field", $"{at}.{property.Name}", $"'{property.Name}' is not a requires field. Fields are: id, version, releases.");
                }
            }

            string? id = ReadEntryString(entry, "id", at);
            string? rangeText = ReadEntryString(entry, "version", at);
            int errorsBeforeReleases = diagnostics.Count;
            ReleaseSource? releases = entry.TryGetProperty("releases", out JsonElement releasesValue)
                ? ReadReleases(releasesValue, $"{at}.releases")
                : null;
            if (id is not null && !ModuleIds.IsValid(id))
            {
                Error("manifest.id", $"{at}.id", $"'{id}' is not a valid module ID. Use {ModuleIds.FormatDescription}.");
                id = null;
            }

            VersionRange? range = null;
            if (rangeText is not null && !VersionRange.TryParse(rangeText, out range))
            {
                Error("requires.range", $"{at}.version", $"'{rangeText}' is not a version range. Use {VersionRange.FormatDescription}.");
            }

            if (id is null || range is null || diagnostics.Count > errorsBeforeReleases)
            {
                return null;
            }

            if (id == ownId)
            {
                Error("requires.self", $"{at}.id", $"A module can't require itself. Remove this entry.");
                return null;
            }

            ModuleRequirement? duplicate = earlier.FirstOrDefault(requirement => requirement.Id == id);
            if (duplicate is not null)
            {
                Error("requires.duplicate", $"{at}.id", $"'{id}' is already required at $.requires[{duplicate.Index}]. List each module once; combine ranges like \">=1.0.0 <2.0.0\".");
                return null;
            }

            return new ModuleRequirement(id, range, index, releases);
        }

        private ReleaseSource? ReadReleases(JsonElement value, string at)
        {
            if (value.ValueKind != JsonValueKind.String)
            {
                Error("manifest.field-type", at, $"\"releases\" must be a string, {ReleaseSource.FormatDescription}, but it is {JsonFiles.Describe(value.ValueKind)}.");
                return null;
            }

            if (!ReleaseSource.TryParse(value.GetString()!, out ReleaseSource? releases))
            {
                Error("manifest.releases", at, $"'{value.GetString()}' is not a release source. Use {ReleaseSource.FormatDescription}, for example \"github:alice/blackapple\".");
                return null;
            }

            return releases;
        }

        private ModuleNative? ReadNative(JsonElement value)
        {
            const string Example = "{ \"domain\": \"Volley.Native.VolleyDomain\" }";
            if (value.ValueKind != JsonValueKind.Object)
            {
                Error("manifest.field-type", "$.native", $"\"native\" must be an object like {Example}, but it is {JsonFiles.Describe(value.ValueKind)}.");
                return null;
            }

            int errorsBefore = diagnostics.Count;
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (!NativeFields.Contains(property.Name))
                {
                    Error("manifest.unknown-field", $"$.native.{property.Name}", $"'{property.Name}' is not a native field. Fields are: {string.Join(", ", NativeFields)}.");
                }
            }

            string? domain = null;
            if (!value.TryGetProperty("domain", out JsonElement domainValue))
            {
                Error("manifest.field-required", "$.native", $"\"native\" has no \"domain\": name the class in {ModuleNative.Directory}/ that implements ITalesDomain, like {Example}.");
            }
            else
            {
                domain = ReadTypeName(domainValue, "$.native.domain", ModuleNative.Directory);
            }

            string? game = value.TryGetProperty("game", out JsonElement gameValue)
                ? ReadTypeName(gameValue, "$.native.game", ModuleNative.GameDirectory)
                : null;
            VersionRange? sdk = null;
            if (value.TryGetProperty("sdk", out JsonElement sdkValue))
            {
                if (sdkValue.ValueKind != JsonValueKind.String || !VersionRange.TryParse(sdkValue.GetString()!, out sdk))
                {
                    Error("manifest.native.sdk", "$.native.sdk", $"\"sdk\" must be a version range string of RustyTales.Sdk, {VersionRange.FormatDescription}.");
                }
            }

            return diagnostics.Count > errorsBefore ? null : new ModuleNative(domain!, game, sdk);
        }

        private string? ReadTypeName(JsonElement value, string at, string folder)
        {
            if (value.ValueKind != JsonValueKind.String || !ModuleNative.IsTypeName(value.GetString()!))
            {
                Error("manifest.native.type", at, $"This must be the full name of a C# class in the module's {folder}/ folder, its namespace and name joined by dots, like \"Volley.Native.VolleyDomain\".");
                return null;
            }

            return value.GetString();
        }

        private string? ReadEntryString(JsonElement entry, string name, string at)
        {
            if (!entry.TryGetProperty(name, out JsonElement value))
            {
                Error("manifest.field-required", at, $"This requires entry has no \"{name}\". Write it like {{ \"id\": \"classic\", \"version\": \"^0.1.0\" }}.");
                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                Error("manifest.field-type", $"{at}.{name}", $"\"{name}\" must be a string, but it is {JsonFiles.Describe(value.ValueKind)}.");
                return null;
            }

            return value.GetString();
        }

        private string? ReadNonEmpty(JsonElement root, string name)
        {
            string? text = ReadString(root, name);
            if (text is not null && text.Trim().Length == 0)
            {
                Error("manifest.field-empty", $"$.{name}", $"\"{name}\" must not be empty. Expected {Describe(name)}.");
                return null;
            }

            return text;
        }

        private string? ReadString(JsonElement root, string name)
        {
            return TryGetField(root, name, JsonValueKind.String, out JsonElement value) ? value.GetString() : null;
        }

        private bool TryGetField(JsonElement root, string name, JsonValueKind kind, out JsonElement value)
        {
            if (!root.TryGetProperty(name, out value))
            {
                Error("manifest.field-required", "$", $"Missing required field \"{name}\" ({Describe(name)}).");
                return false;
            }

            if (value.ValueKind != kind)
            {
                Error("manifest.field-type", $"$.{name}", $"\"{name}\" must be {Describe(name)}, but it is {JsonFiles.Describe(value.ValueKind)}.");
                return false;
            }

            return true;
        }

        private static string Describe(string field)
        {
            return Fields.First(entry => entry.Name == field).Description;
        }

        private ModuleScripts? ReadScripts(JsonElement value)
        {
            const string Example = "{ \"files\": [\"scripts/drill.ts\"], \"state\": { \"phase\": \"clear\" } }";
            int errorsBefore = diagnostics.Count;
            if (value.ValueKind != JsonValueKind.Object)
            {
                Error("manifest.field-type", "$.scripts", $"\"scripts\" must be an object like {Example}, but it is {JsonFiles.Describe(value.ValueKind)}.");
                return null;
            }

            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (!ScriptsFields.Contains(property.Name))
                {
                    Error("manifest.unknown-field", $"$.scripts.{property.Name}", $"'{property.Name}' is not a scripts field. Fields are: {string.Join(", ", ScriptsFields)}.");
                }
            }

            List<string> files = [];
            if (!value.TryGetProperty("files", out JsonElement filesValue) || filesValue.ValueKind != JsonValueKind.Array || filesValue.GetArrayLength() == 0)
            {
                Error("manifest.scripts.files", "$.scripts.files", $"\"scripts\" needs \"files\": a non-empty array of TypeScript paths under {ModuleScripts.Directory}/, like {Example}.");
            }
            else
            {
                int index = 0;
                foreach (JsonElement file in filesValue.EnumerateArray())
                {
                    string at = $"$.scripts.files[{index++}]";
                    if (file.ValueKind != JsonValueKind.String || !ModuleScripts.IsSourcePath(file.GetString()!))
                    {
                        Error("manifest.scripts.files", at, $"Each script file is a path under {ModuleScripts.Directory}/ (not {ModuleScripts.OutDirectory}/) ending in .ts, with forward slashes, like \"scripts/drill.ts\".");
                    }
                    else if (files.Contains(file.GetString()!))
                    {
                        Error("manifest.scripts.files", at, $"{file.GetString()} is listed twice.");
                    }
                    else
                    {
                        files.Add(file.GetString()!);
                    }
                }
            }

            List<ScriptStateField> state = [];
            if (value.TryGetProperty("state", out JsonElement stateValue))
            {
                if (stateValue.ValueKind != JsonValueKind.Object)
                {
                    Error("manifest.field-type", "$.scripts.state", $"\"state\" must be an object of field names to starting values, like {Example}.");
                }
                else
                {
                    foreach (JsonProperty field in stateValue.EnumerateObject())
                    {
                        string at = $"$.scripts.state.{field.Name}";
                        if (!ModuleScripts.IsFieldName(field.Name))
                        {
                            Error("manifest.scripts.state", at, $"'{field.Name}' isn't a state field name: use a lowercase letter, then lowercase letters, digits and underscores.");
                            continue;
                        }

                        if (ReadStateField(field.Name, field.Value, at, allowPrivate: true) is ScriptStateField parsedField)
                        {
                            state.Add(parsedField);
                        }
                    }
                }
            }

            ModuleScriptExports? exports = null;
            if (value.TryGetProperty("exports", out JsonElement exportsValue))
            {
                exports = ReadScriptExports(exportsValue);
            }

            List<ScriptBehavior> behaviors = [];
            if (value.TryGetProperty("behaviors", out JsonElement behaviorsValue))
            {
                if (behaviorsValue.ValueKind != JsonValueKind.Object)
                {
                    Error("manifest.field-type", "$.scripts.behaviors", $"\"behaviors\" must be an object mapping behavior names to {ScriptBehavior.FormatDescription}, but it is {JsonFiles.Describe(behaviorsValue.ValueKind)}.");
                }
                else
                {
                    foreach (JsonProperty entry in behaviorsValue.EnumerateObject())
                    {
                        string at = $"$.scripts.behaviors.{entry.Name}";
                        if (!ModuleScripts.IsFieldName(entry.Name))
                        {
                            Error("manifest.scripts.behaviors", at, $"'{entry.Name}' isn't a behavior name: use a lowercase letter, then lowercase letters, digits and underscores, like \"timed_explosive\".");
                            continue;
                        }

                        if (ReadBehavior(entry.Name, entry.Value, at) is ScriptBehavior behavior)
                        {
                            behaviors.Add(behavior);
                        }
                    }
                }
            }

            List<ScriptStateField> characterData = [];
            if (value.TryGetProperty("character_data", out JsonElement characterDataValue))
            {
                if (characterDataValue.ValueKind != JsonValueKind.Object)
                {
                    Error("manifest.field-type", "$.scripts.character_data", $"\"character_data\" must be an object mapping names to {{ \"type\": <schema>, \"default\": <value> }}, but it is {JsonFiles.Describe(characterDataValue.ValueKind)}.");
                }
                else
                {
                    foreach (JsonProperty entry in characterDataValue.EnumerateObject())
                    {
                        string at = $"$.scripts.character_data.{entry.Name}";
                        if (!ModuleScripts.IsFieldName(entry.Name))
                        {
                            Error("manifest.scripts.character_data", at, $"'{entry.Name}' isn't a character data name: use a lowercase letter, then lowercase letters, digits and underscores, like \"person\".");
                            continue;
                        }

                        if (ReadStateField(entry.Name, entry.Value, at, "manifest.scripts.character_data") is ScriptStateField data)
                        {
                            characterData.Add(data);
                        }
                    }
                }
            }

            List<ScriptSimulation> simulations = [];
            if (value.TryGetProperty("simulations", out JsonElement simulationsValue))
            {
                if (simulationsValue.ValueKind != JsonValueKind.Object)
                {
                    Error("manifest.field-type", "$.scripts.simulations", $"\"simulations\" must be an object mapping simulation names to {ScriptSimulation.FormatDescription}, but it is {JsonFiles.Describe(simulationsValue.ValueKind)}.");
                }
                else
                {
                    foreach (JsonProperty entry in simulationsValue.EnumerateObject())
                    {
                        string at = $"$.scripts.simulations.{entry.Name}";
                        if (!ModuleScripts.IsFieldName(entry.Name))
                        {
                            Error("manifest.scripts.simulations", at, $"'{entry.Name}' isn't a simulation name: use a lowercase letter, then lowercase letters, digits and underscores, like \"floors\".");
                        }
                        else if (ReadSimulation(entry.Name, entry.Value, at) is ScriptSimulation simulation)
                        {
                            simulations.Add(simulation);
                        }
                    }
                }
            }

            return diagnostics.Count > errorsBefore ? null : new ModuleScripts(files, state, exports, behaviors, characterData, simulations);
        }

        private ScriptSimulation? ReadSimulation(string name, JsonElement value, string at)
        {
            const string Rule = "manifest.scripts.simulations";
            if (value.ValueKind != JsonValueKind.Object)
            {
                Error(Rule, at, $"Simulation '{name}' must be an object {ScriptSimulation.FormatDescription}, but it is {JsonFiles.Describe(value.ValueKind)}.");
                return null;
            }

            int before = diagnostics.Count;
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (!SimulationFields.Contains(property.Name))
                {
                    Error("manifest.unknown-field", $"{at}.{property.Name}", $"'{property.Name}' is not a simulation field. Fields are: {string.Join(", ", SimulationFields)}.");
                }
            }

            string? description = ReadOptionalDescription(value, at);
            ScriptRecordType? state = null;
            if (!value.TryGetProperty("state", out JsonElement stateEl))
            {
                Error(Rule, at, $"Simulation '{name}' needs \"state\": the record each of its groups keeps, like {{ \"record\": {{ \"food\": \"number\" }} }} or the name of one in schemas.");
            }
            else if (ReadNamedOrInline(stateEl, $"{at}.state") is ScriptSchemaType stateType)
            {
                state = stateType as ScriptRecordType;
                if (state is null || state.Nullable)
                {
                    state = null;
                    Error(Rule, $"{at}.state", $"A simulation's state is a record that is never null, but this is {stateType.Describe()}.");
                }
            }

            ScriptSchemaType? message = value.TryGetProperty("message", out JsonElement messageEl)
                ? ReadNamedOrInline(messageEl, $"{at}.message")
                : null;
            return diagnostics.Count > before || state is null ? null : new ScriptSimulation(name, state, message, description);

            // "Floor" names a shape in this module's schemas; anything else is a schema written here.
            ScriptSchemaType? ReadNamedOrInline(JsonElement schema, string schemaAt) =>
                schema.ValueKind == JsonValueKind.String && _schemas.TryGetValue(schema.GetString()!, out ScriptSchemaType? named)
                    ? named
                    : ScriptSchema.Parse(schema, schemaAt, Error, Rule, _schemas);
        }

        private ScriptBehavior? ReadBehavior(string name, JsonElement value, string at)
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                Error("manifest.scripts.behaviors", at, $"Behavior '{name}' must be an object {ScriptBehavior.FormatDescription}, but it is {JsonFiles.Describe(value.ValueKind)}.");
                return null;
            }

            int before = diagnostics.Count;
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (!BehaviorFields.Contains(property.Name))
                {
                    Error("manifest.unknown-field", $"{at}.{property.Name}", $"'{property.Name}' is not a behavior field. Fields are: {string.Join(", ", BehaviorFields)}.");
                }
            }

            string? description = ReadOptionalDescription(value, at);
            List<string> owners = [];
            if (value.TryGetProperty("owners", out JsonElement ownersEl))
            {
                if (ownersEl.ValueKind != JsonValueKind.Array || ownersEl.GetArrayLength() == 0)
                {
                    Error("manifest.scripts.behaviors", $"{at}.owners", $"\"owners\" is a non-empty array of owner kinds, like [\"{ScriptBehavior.BoardObjectOwner}\"]. Owner kinds: {string.Join(", ", ScriptBehavior.OwnerKinds)}.");
                }
                else
                {
                    int index = 0;
                    foreach (JsonElement owner in ownersEl.EnumerateArray())
                    {
                        string ownerAt = $"{at}.owners[{index++}]";
                        if (owner.ValueKind != JsonValueKind.String || !ScriptBehavior.OwnerKinds.Contains(owner.GetString()!))
                        {
                            Error("manifest.scripts.behaviors", ownerAt, $"An owner kind is one of {string.Join(", ", ScriptBehavior.OwnerKinds)}.");
                        }
                        else if (!owners.Contains(owner.GetString()!))
                        {
                            owners.Add(owner.GetString()!);
                        }
                    }
                }
            }
            else
            {
                owners.Add(ScriptBehavior.BoardObjectOwner);
            }

            ScriptRecordType? config = value.TryGetProperty("config", out JsonElement configEl)
                ? ScriptSchema.ParseFieldMap(configEl, $"{at}.config", Error, "manifest.scripts.behaviors", _schemas)
                : ScriptRecordType.Empty;

            List<ScriptStateField> state = [];
            if (value.TryGetProperty("state", out JsonElement stateEl))
            {
                if (stateEl.ValueKind != JsonValueKind.Object)
                {
                    Error("manifest.field-type", $"{at}.state", "A behavior's \"state\" must be an object of field names to starting values, like { \"armed\": false, \"lit_at\": { \"type\": \"number?\", \"default\": null } }.");
                }
                else
                {
                    foreach (JsonProperty field in stateEl.EnumerateObject())
                    {
                        string fieldAt = $"{at}.state.{field.Name}";
                        if (!ModuleScripts.IsFieldName(field.Name))
                        {
                            Error("manifest.scripts.behaviors", fieldAt, $"'{field.Name}' isn't a state field name: use a lowercase letter, then lowercase letters, digits and underscores.");
                            continue;
                        }

                        if (ReadStateField(field.Name, field.Value, fieldAt, "manifest.scripts.behaviors") is ScriptStateField parsed)
                        {
                            state.Add(parsed);
                        }
                    }
                }
            }

            return diagnostics.Count > before || config is null
                ? null
                : new ScriptBehavior(name, description, owners, config, state);
        }

        private ScriptStateField? ReadStateField(string name, JsonElement value, string at, string rule = "manifest.scripts.state", bool allowPrivate = false)
        {
            if (ScriptSchema.InferScalar(value) is ScriptPrimitiveType primitive)
            {
                JsonElement? normalized = ScriptSchema.NormalizeJson(value, primitive, at, (path, message) => Error(rule, path, message));
                return normalized is JsonElement ok ? new ScriptStateField(name, primitive, ok) : null;
            }

            if (value.ValueKind != JsonValueKind.Object)
            {
                Error(rule, at, allowPrivate
                    ? "A state field is either a scalar default (number, true or false, or string) or an object { \"type\": <schema>, \"default\": <value>, \"private\"?: boolean }."
                    : "A state field is either a scalar default (number, true or false, or string) or an object { \"type\": <schema>, \"default\": <value> }.");
                return null;
            }

            string[] allowedFields = allowPrivate ? ScriptStateObjectFields : StateObjectFields;
            int before = diagnostics.Count;
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (!allowedFields.Contains(property.Name))
                {
                    Error(rule, $"{at}.{property.Name}", allowPrivate
                        ? $"'{property.Name}' is not a typed state field key. Use {{ \"type\": <schema>, \"default\": <value>, \"private\"?: boolean }}."
                        : $"'{property.Name}' is not a typed state field key. Use {{ \"type\": <schema>, \"default\": <value> }}.");
                }
            }

            bool isPrivate = false;
            if (allowPrivate && value.TryGetProperty("private", out JsonElement privateEl))
            {
                if (privateEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    isPrivate = privateEl.GetBoolean();
                }
                else
                {
                    Error(rule, $"{at}.private", $"\"private\" must be true or false, but it is {JsonFiles.Describe(privateEl.ValueKind)}.");
                }
            }

            ScriptSchemaType? schema = null;
            if (!value.TryGetProperty("type", out JsonElement typeEl))
            {
                Error(rule, at, "A structured state field needs \"type\" (its schema) and \"default\" (its starting value), like { \"type\": \"string[]\", \"default\": [] }.");
            }
            else
            {
                schema = ScriptSchema.Parse(typeEl, $"{at}.type", Error, rule, _schemas);
            }

            if (!value.TryGetProperty("default", out JsonElement defaultEl))
            {
                Error(rule, at, "A structured state field needs \"default\" (its starting value matching \"type\"), like { \"type\": \"string[]\", \"default\": [] }.");
            }
            else if (schema is not null && diagnostics.Count == before)
            {
                JsonElement? normalized = ScriptSchema.NormalizeJson(defaultEl, schema, $"{at}.default", (path, message) => Error(rule, path, message));
                if (normalized is JsonElement ok && diagnostics.Count == before)
                {
                    return new ScriptStateField(name, schema, ok, isPrivate);
                }
            }

            return null;
        }

        private ModuleScriptExports? ReadScriptExports(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                Error("manifest.field-type", "$.scripts.exports", $"\"exports\" must be an object with optional \"queries\", \"actions\", and \"events\", but it is {JsonFiles.Describe(value.ValueKind)}.");
                return null;
            }

            int before = diagnostics.Count;
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (!ExportsFields.Contains(property.Name))
                {
                    Error("manifest.unknown-field", $"$.scripts.exports.{property.Name}", $"'{property.Name}' is not a scripts.exports field. Fields are: {string.Join(", ", ExportsFields)}.");
                }
            }

            List<ScriptExportQuery> queries = [];
            if (value.TryGetProperty("queries", out JsonElement queriesEl))
            {
                if (queriesEl.ValueKind != JsonValueKind.Object)
                {
                    Error("manifest.field-type", "$.scripts.exports.queries", $"\"queries\" must be an object mapping query names to {{ \"params\"?, \"returns\", \"description\"? }}, but it is {JsonFiles.Describe(queriesEl.ValueKind)}.");
                }
                else
                {
                    foreach (JsonProperty entry in queriesEl.EnumerateObject())
                    {
                        string at = $"$.scripts.exports.queries.{entry.Name}";
                        if (!ModuleScripts.IsFieldName(entry.Name))
                        {
                            Error("manifest.scripts.exports", at, $"'{entry.Name}' isn't a valid export name: use a lowercase letter, then lowercase letters, digits and underscores.");
                            continue;
                        }

                        if (ReadExportQuery(entry.Name, entry.Value, at) is ScriptExportQuery query)
                        {
                            queries.Add(query);
                        }
                    }
                }
            }

            List<ScriptExportAction> actions = [];
            if (value.TryGetProperty("actions", out JsonElement actionsEl))
            {
                if (actionsEl.ValueKind != JsonValueKind.Object)
                {
                    Error("manifest.field-type", "$.scripts.exports.actions", $"\"actions\" must be an object mapping action names to {{ \"params\"?, \"description\"? }}, but it is {JsonFiles.Describe(actionsEl.ValueKind)}.");
                }
                else
                {
                    foreach (JsonProperty entry in actionsEl.EnumerateObject())
                    {
                        string at = $"$.scripts.exports.actions.{entry.Name}";
                        if (!ModuleScripts.IsFieldName(entry.Name))
                        {
                            Error("manifest.scripts.exports", at, $"'{entry.Name}' isn't a valid export name: use a lowercase letter, then lowercase letters, digits and underscores.");
                            continue;
                        }

                        if (ReadExportAction(entry.Name, entry.Value, at) is ScriptExportAction action)
                        {
                            actions.Add(action);
                        }
                    }
                }
            }

            List<ScriptExportEvent> events = [];
            if (value.TryGetProperty("events", out JsonElement eventsEl))
            {
                if (eventsEl.ValueKind != JsonValueKind.Object)
                {
                    Error("manifest.field-type", "$.scripts.exports.events", $"\"events\" must be an object mapping event names to {{ \"payload\"?, \"description\"? }}, but it is {JsonFiles.Describe(eventsEl.ValueKind)}.");
                }
                else
                {
                    foreach (JsonProperty entry in eventsEl.EnumerateObject())
                    {
                        string at = $"$.scripts.exports.events.{entry.Name}";
                        if (!ModuleScripts.IsFieldName(entry.Name))
                        {
                            Error("manifest.scripts.exports", at, $"'{entry.Name}' isn't a valid export name: use a lowercase letter, then lowercase letters, digits and underscores.");
                            continue;
                        }

                        if (ReadExportEvent(entry.Name, entry.Value, at) is ScriptExportEvent ev)
                        {
                            events.Add(ev);
                        }
                    }
                }
            }

            return diagnostics.Count > before ? null : new ModuleScriptExports(queries, actions, events);
        }

        private ScriptExportQuery? ReadExportQuery(string name, JsonElement value, string at)
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                Error("manifest.scripts.exports", at, $"Exported query '{name}' must be an object {{ \"params\"?, \"returns\", \"description\"? }}, but it is {JsonFiles.Describe(value.ValueKind)}.");
                return null;
            }

            int before = diagnostics.Count;
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (!ExportQueryFields.Contains(property.Name))
                {
                    Error("manifest.unknown-field", $"{at}.{property.Name}", $"'{property.Name}' is not an exported query field. Fields are: {string.Join(", ", ExportQueryFields)}.");
                }
            }

            string? description = ReadOptionalDescription(value, at);
            ScriptRecordType? parameters = value.TryGetProperty("params", out JsonElement paramsEl)
                ? ScriptSchema.ParseFieldMap(paramsEl, $"{at}.params", Error, "manifest.scripts.exports", _schemas)
                : ScriptRecordType.Empty;

            ScriptSchemaType? returns = null;
            if (!value.TryGetProperty("returns", out JsonElement returnsEl))
            {
                Error("manifest.scripts.exports", at, $"Exported query '{name}' needs \"returns\" (a schema type, such as \"number\" or {{ \"record\": {{ ... }} }}).");
            }
            else
            {
                returns = ScriptSchema.Parse(returnsEl, $"{at}.returns", Error, "manifest.scripts.exports", _schemas);
            }

            return diagnostics.Count > before || parameters is null || returns is null
                ? null
                : new ScriptExportQuery(name, parameters, returns, description);
        }

        private ScriptExportAction? ReadExportAction(string name, JsonElement value, string at)
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                Error("manifest.scripts.exports", at, $"Exported action '{name}' must be an object {{ \"params\"?, \"description\"? }}, but it is {JsonFiles.Describe(value.ValueKind)}.");
                return null;
            }

            int before = diagnostics.Count;
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (!ExportActionFields.Contains(property.Name))
                {
                    Error("manifest.unknown-field", $"{at}.{property.Name}", $"'{property.Name}' is not an exported action field. Fields are: {string.Join(", ", ExportActionFields)}.");
                }
            }

            string? description = ReadOptionalDescription(value, at);
            ScriptRecordType? parameters = value.TryGetProperty("params", out JsonElement paramsEl)
                ? ScriptSchema.ParseFieldMap(paramsEl, $"{at}.params", Error, "manifest.scripts.exports", _schemas)
                : ScriptRecordType.Empty;

            return diagnostics.Count > before || parameters is null
                ? null
                : new ScriptExportAction(name, parameters, description);
        }

        private ScriptExportEvent? ReadExportEvent(string name, JsonElement value, string at)
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                Error("manifest.scripts.exports", at, $"Exported event '{name}' must be an object {{ \"payload\"?, \"description\"? }}, but it is {JsonFiles.Describe(value.ValueKind)}.");
                return null;
            }

            int before = diagnostics.Count;
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (!ExportEventFields.Contains(property.Name))
                {
                    Error("manifest.unknown-field", $"{at}.{property.Name}", $"'{property.Name}' is not an exported event field. Fields are: {string.Join(", ", ExportEventFields)}.");
                }
            }

            string? description = ReadOptionalDescription(value, at);
            ScriptSchemaType? payload = value.TryGetProperty("payload", out JsonElement payloadEl)
                ? ScriptSchema.Parse(payloadEl, $"{at}.payload", Error, "manifest.scripts.exports", _schemas)
                : ScriptRecordType.Empty;

            return diagnostics.Count > before || payload is null
                ? null
                : new ScriptExportEvent(name, payload, description);
        }

        private string? ReadOptionalDescription(JsonElement obj, string at)
        {
            if (!obj.TryGetProperty("description", out JsonElement descEl))
            {
                return null;
            }

            if (descEl.ValueKind != JsonValueKind.String)
            {
                Error("manifest.field-type", $"{at}.description", $"\"description\" must be a string, but it is {JsonFiles.Describe(descEl.ValueKind)}.");
                return null;
            }

            string text = descEl.GetString()!.Trim();
            return text.Length == 0 ? null : text;
        }

        private IReadOnlyList<ModuleOption>? ReadOptions(JsonElement value)
        {
            int errorsBefore = diagnostics.Count;
            if (value.ValueKind != JsonValueKind.Array)
            {
                Error("manifest.field-type", "$.options", $"\"options\" must be an array of option objects, but it is {JsonFiles.Describe(value.ValueKind)}.");
                return null;
            }

            List<ModuleOption> list = [];
            HashSet<string> seen = new(StringComparer.Ordinal);
            int index = 0;
            foreach (JsonElement item in value.EnumerateArray())
            {
                string at = $"$.options[{index++}]";
                ModuleOption? parsed = ParseOption(item, at, seen, Error);
                if (parsed is not null)
                {
                    list.Add(parsed);
                }
            }

            return diagnostics.Count > errorsBefore ? null : list;
        }

        private void Error(string rule, string jsonPath, string message)
        {
            diagnostics.Add(new ModuleDiagnostic(rule, message, _module, source.ManifestPath, jsonPath));
        }
    }

    /// <summary>Parses and validates one declarative <see cref="ModuleOption"/> JSON object (shared by manifest and campaign definitions).</summary>
    public static ModuleOption? ParseOption(
        JsonElement item,
        string at,
        HashSet<string> seen,
        Action<string, string, string> error)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            error("options.type", at, $"Each option entry must be a JSON object, but it is {JsonFiles.Describe(item.ValueKind)}.");
            return null;
        }

        bool valid = true;
        foreach (JsonProperty prop in item.EnumerateObject())
        {
            if (!OptionFields.Contains(prop.Name))
            {
                error("options.unknown-field", $"{at}.{prop.Name}", $"'{prop.Name}' is not an option field. Fields are: {string.Join(", ", OptionFields)}.");
                valid = false;
            }
        }

        string? id = null;
        if (!item.TryGetProperty("id", out JsonElement idEl) || idEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(idEl.GetString()))
        {
            error("options.id", $"{at}.id", "An option requires a non-empty string \"id\".");
            valid = false;
        }
        else
        {
            id = idEl.GetString()!.Trim();
            if (!ModuleScripts.IsFieldName(id))
            {
                error("options.id", $"{at}.id", $"Option id '{id}' must start with a lowercase letter and contain only lowercase letters, digits, and underscores.");
                valid = false;
            }
            else if (!seen.Add(id))
            {
                error("options.duplicate", $"{at}.id", $"Duplicate option id '{id}'.");
                valid = false;
            }
        }

        string? label = null;
        if (!item.TryGetProperty("label", out JsonElement labelEl) || labelEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(labelEl.GetString()))
        {
            error("options.label", $"{at}.label", "An option requires a non-empty string \"label\".");
            valid = false;
        }
        else
        {
            label = labelEl.GetString()!.Trim();
        }

        string? description = null;
        if (item.TryGetProperty("description", out JsonElement descEl))
        {
            if (descEl.ValueKind != JsonValueKind.String)
            {
                error("options.description", $"{at}.description", $"\"description\" must be a string, not {JsonFiles.Describe(descEl.ValueKind)}.");
                valid = false;
            }
            else
            {
                description = descEl.GetString();
            }
        }

        string? kind = null;
        if (!item.TryGetProperty("kind", out JsonElement kindEl) || kindEl.ValueKind != JsonValueKind.String || !ModuleOption.Kinds.Contains(kindEl.GetString()!))
        {
            error("options.kind", $"{at}.kind", $"\"kind\" must be one of: {string.Join(", ", ModuleOption.Kinds)}.");
            valid = false;
        }
        else
        {
            kind = kindEl.GetString()!;
        }

        List<ModuleOptionChoice>? choices = null;
        if (item.TryGetProperty("choices", out JsonElement choicesEl))
        {
            if (choicesEl.ValueKind != JsonValueKind.Array || choicesEl.GetArrayLength() == 0)
            {
                error("options.choices", $"{at}.choices", "\"choices\" must be a non-empty array of strings or { \"value\", \"label\" } objects.");
                valid = false;
            }
            else
            {
                choices = [];
                HashSet<string> seenChoice = new(StringComparer.Ordinal);
                int ci = 0;
                foreach (JsonElement c in choicesEl.EnumerateArray())
                {
                    string cat = $"{at}.choices[{ci++}]";
                    if (c.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(c.GetString()))
                    {
                        string v = c.GetString()!;
                        if (seenChoice.Add(v))
                        {
                            choices.Add(new ModuleOptionChoice(v, v));
                        }
                    }
                    else if (c.ValueKind == JsonValueKind.Object
                        && c.TryGetProperty("value", out JsonElement cv) && cv.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cv.GetString())
                        && c.TryGetProperty("label", out JsonElement cl) && cl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cl.GetString()))
                    {
                        string v = cv.GetString()!;
                        if (seenChoice.Add(v))
                        {
                            choices.Add(new ModuleOptionChoice(v, cl.GetString()!));
                        }
                    }
                    else
                    {
                        error("options.choices", cat, "Each choice must be a non-empty string or an object with non-empty \"value\" and \"label\".");
                        valid = false;
                    }
                }
            }
        }

        double? min = null, max = null, step = null;
        if (item.TryGetProperty("min", out JsonElement minEl))
        {
            if (minEl.ValueKind != JsonValueKind.Number)
            {
                error("options.min", $"{at}.min", "\"min\" must be a number.");
                valid = false;
            }
            else
            {
                min = minEl.GetDouble();
            }
        }

        if (item.TryGetProperty("max", out JsonElement maxEl))
        {
            if (maxEl.ValueKind != JsonValueKind.Number)
            {
                error("options.max", $"{at}.max", "\"max\" must be a number.");
                valid = false;
            }
            else
            {
                max = maxEl.GetDouble();
            }
        }

        if (item.TryGetProperty("step", out JsonElement stepEl))
        {
            if (stepEl.ValueKind != JsonValueKind.Number || stepEl.GetDouble() <= 0)
            {
                error("options.step", $"{at}.step", "\"step\" must be a positive number.");
                valid = false;
            }
            else
            {
                step = stepEl.GetDouble();
            }
        }

        if (kind == ModuleOption.SelectKind && (choices is null || choices.Count == 0))
        {
            error("options.choices", $"{at}.choices", "A \"select\" option requires a non-empty \"choices\" array.");
            valid = false;
        }

        if (kind == ModuleOption.RangeKind)
        {
            if (min is null || max is null || min.Value >= max.Value)
            {
                error("options.range", at, "A \"range\" option requires numeric \"min\" and \"max\" with min < max.");
                valid = false;
            }
        }

        Value defaultVal = default;
        if (!item.TryGetProperty("default", out JsonElement defEl))
        {
            error("options.default", $"{at}.default", "An option requires a \"default\" value.");
            valid = false;
        }
        else if (kind == ModuleOption.ToggleKind)
        {
            if (defEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error("options.default", $"{at}.default", "A \"toggle\" option's default must be true or false.");
                valid = false;
            }
            else
            {
                defaultVal = Value.Of(defEl.GetBoolean());
            }
        }
        else if (kind == ModuleOption.SelectKind)
        {
            if (defEl.ValueKind != JsonValueKind.String || (choices is not null && !choices.Any(c => c.Value == defEl.GetString())))
            {
                error("options.default", $"{at}.default", "A \"select\" option's default must match one of its \"choices\" values.");
                valid = false;
            }
            else
            {
                defaultVal = Value.Of(defEl.GetString()!);
            }
        }
        else if (kind == ModuleOption.RangeKind)
        {
            if (defEl.ValueKind != JsonValueKind.Number)
            {
                error("options.default", $"{at}.default", "A \"range\" option's default must be a number.");
                valid = false;
            }
            else
            {
                double dv = defEl.GetDouble();
                if (min is not null && max is not null && (dv < min.Value || dv > max.Value))
                {
                    error("options.default", $"{at}.default", $"\"default\" ({dv}) must be within [{min.Value}, {max.Value}].");
                    valid = false;
                }

                defaultVal = Value.Of(defEl.GetDecimal());
            }
        }

        string? command = OptionalNonEmptyString(item, "command", at, error, ref valid);
        string? scriptState = OptionalNonEmptyString(item, "script_state", at, error, ref valid);
        string? variable = OptionalNonEmptyString(item, "variable", at, error, ref valid);

        return valid && id is not null && label is not null && kind is not null
            ? new ModuleOption(id, label, kind, defaultVal, description, min, max, step, choices, command, scriptState, variable)
            : null;
    }

    private static string? OptionalNonEmptyString(JsonElement item, string name, string at, Action<string, string, string> error, ref bool valid)
    {
        if (!item.TryGetProperty(name, out JsonElement el))
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(el.GetString()))
        {
            error($"options.{name}", $"{at}.{name}", $"\"{name}\" must be a non-empty string.");
            valid = false;
            return null;
        }

        return el.GetString()!.Trim();
    }
}
