using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;

namespace RustyTales.Core.Modules;

/// <summary>One patch entry that was applied while loading a module set.</summary>
public sealed record AppliedPatch(
    string PatchId,
    string Module,
    string File,
    string RootPath,
    string TargetType,
    string TargetId,
    IReadOnlyList<string> Fields);

/// <summary>
/// An area that names a generator (<c>"generate"</c>), composed but not yet
/// read: it becomes a definition once the generator can run.
/// </summary>
internal sealed record PendingArea(
    JsonObject Json,
    string Module,
    string File,
    string RootPath,
    IReadOnlyDictionary<string, FieldOrigin>? Origins,
    IReadOnlyDictionary<string, FieldOrigin>? Removed);

/// <summary>
/// Applies <c>patch</c> definitions in module load order and resolves
/// <c>extends</c> inheritance before each resulting definition is checked by
/// <see cref="DefinitionReader"/>.
/// </summary>
internal static class DefinitionComposer
{
    public static (List<Definition> Definitions, List<AppliedPatch> Patches, List<PendingArea> Generated) Compose(
        IReadOnlyList<LoadedModule> modules,
        IReadOnlyList<RawDefinition> rawEntries,
        List<ModuleDiagnostic> diagnostics,
        DomainRegistry domains)
    {
        Dictionary<string, ModuleManifest> manifests = [];
        Dictionary<string, HashSet<string>> visibleModules = [];
        foreach (LoadedModule module in modules)
        {
            manifests[module.Manifest.Id] = module.Manifest;
            HashSet<string> visible = [module.Manifest.Id];
            visible.UnionWith(module.Requires.Select(requirement => requirement.Id));
            visibleModules[module.Manifest.Id] = visible;
        }

        List<RawDefinition> rawPatches = [];
        List<Draft> drafts = [];
        Dictionary<(string Type, string Module, string Id), Draft> byKey = [];
        foreach (RawDefinition raw in rawEntries)
        {
            if (raw.Type == DefinitionTypes.Patch)
            {
                rawPatches.Add(raw);
                continue;
            }

            string? id = raw.Json.TryGetProperty("id", out JsonElement idElement) && idElement.ValueKind == JsonValueKind.String
                ? idElement.GetString()
                : null;
            Add(new Draft(raw, id, BlocksOf(raw.Type, domains)));
        }

        void Add(Draft draft)
        {
            drafts.Add(draft);
            if (!string.IsNullOrEmpty(draft.Id))
            {
                byKey.TryAdd((draft.Raw.Type.Name, draft.Raw.Module, draft.Id), draft);
            }
        }

        // Areas first: who an area writes, inherits or is patched to have are definitions that others can extend and patch.
        List<AppliedPatch> appliedPatches = [];
        Dictionary<(string Module, string Id), RawDefinition> seenPatches = [];
        foreach (RawDefinition rawPatch in rawPatches.Where(TargetsArea))
        {
            ApplyPatch(rawPatch, manifests, visibleModules, byKey, seenPatches, appliedPatches, diagnostics, domains);
        }

        foreach (Draft area in drafts.Where(draft => draft.Raw.Type == DefinitionTypes.Area).ToList())
        {
            if (!ResolveExtends(area, [], visibleModules, byKey, diagnostics) || IsGenerated(area))
            {
                // A generated area's people are known once it is made.
                continue;
            }

            foreach (Draft written in WrittenIn(area, diagnostics, domains))
            {
                Add(written);
            }
        }

        foreach (RawDefinition rawPatch in rawPatches.Where(raw => !TargetsArea(raw)))
        {
            ApplyPatch(rawPatch, manifests, visibleModules, byKey, seenPatches, appliedPatches, diagnostics, domains);
        }

        foreach (Draft draft in drafts)
        {
            ResolveExtends(draft, [], visibleModules, byKey, diagnostics);
        }

        List<Definition> definitions = [];
        List<PendingArea> generated = [];
        foreach (Draft draft in drafts)
        {
            if (draft.State == ResolveState.Failed)
            {
                continue;
            }

            if (draft.Raw.Type == DefinitionTypes.Area && IsGenerated(draft))
            {
                JsonObject json = draft.Json ?? JsonNode.Parse(draft.Raw.Json.GetRawText())!.AsObject();
                generated.Add(new PendingArea(json, draft.Raw.Module, draft.Raw.File, draft.Raw.RootPath, draft.Origins, draft.Removed));
                continue;
            }

            string schemaModule = draft.Origins is not null && draft.Origins.TryGetValue("schema", out FieldOrigin? schemaOrigin)
                ? schemaOrigin.Module
                : draft.Raw.Module;
            if (Read(draft, diagnostics, domains, manifests[schemaModule].SchemasOrEmpty) is Definition definition)
            {
                if (definition.Type == DefinitionTypes.Scene)
                {
                    definitions.AddRange(SceneLowerer.Lower(definition, diagnostics, domains));
                }
                else
                {
                    definitions.Add(definition);
                }
            }
        }

        return (definitions, appliedPatches, generated);
    }

    /// <summary>
    /// Reads the people written in areas made after the module set was composed, whose <c>extends</c> name characters
    /// <paramref name="rules"/> has or each other.
    /// </summary>
    internal static List<Definition> ReadWritten(IReadOnlyList<WrittenCharacter> written, RuleSet rules, List<ModuleDiagnostic> diagnostics)
    {
        IReadOnlyList<string> blocks = BlocksOf(DefinitionTypes.Character, rules.Domains);
        List<Draft> drafts = [.. written.Select(character => Draft.Of(character, blocks))];
        Dictionary<(string Type, string Module, string Id), Draft> byKey = [];
        if (drafts.Any(draft => draft.Raw.Json.TryGetProperty("extends", out _)))
        {
            foreach (Definition known in rules.OfType(DefinitionTypes.Character))
            {
                byKey[(known.Type.Name, known.Module, known.Id)] = new Draft(new RawDefinition(known.Type, known.Module, known.File, known.RootPath, known.Json), known.Id, blocks)
                {
                    State = ResolveState.Done,
                    Origins = known.FieldOrigins?.ToDictionary(StringComparer.Ordinal),
                };
            }

            foreach (Draft draft in drafts)
            {
                byKey[(draft.Raw.Type.Name, draft.Raw.Module, draft.Id!)] = draft;
            }
        }

        List<Definition> definitions = [];
        foreach (Draft draft in drafts)
        {
            if (ResolveExtends(draft, [], rules.VisibleModules, byKey, diagnostics) && Read(draft, diagnostics, rules.Domains, null) is Definition definition)
            {
                definitions.Add(definition);
            }
        }

        return definitions;
    }

    private static Definition? Read(Draft draft, List<ModuleDiagnostic> diagnostics, DomainRegistry domains, IReadOnlyDictionary<string, ScriptSchemaType>? schemas)
    {
        if (draft.Json is null)
        {
            return DefinitionReader.Read(draft.Raw.Json, draft.Raw.Module, draft.Raw.File, diagnostics, domains, draft.Raw.RootPath, schemas: schemas, inArea: draft.InArea);
        }

        using JsonDocument document = JsonDocument.Parse(draft.Json.ToJsonString());
        return DefinitionReader.Read(
            document.RootElement,
            draft.Raw.Module,
            draft.Raw.File,
            diagnostics,
            domains,
            draft.Raw.RootPath,
            draft.Origins,
            draft.Removed,
            schemas,
            draft.InArea);
    }

    private static bool TargetsArea(RawDefinition patch) =>
        patch.Json.TryGetProperty("target_type", out JsonElement type) && type.ValueKind == JsonValueKind.String && type.GetString() == DefinitionTypes.Area.Name;

    private static bool IsGenerated(Draft area) => area.Json?.ContainsKey("generate") ?? area.Raw.Json.TryGetProperty("generate", out _);

    private static IEnumerable<Draft> WrittenIn(Draft area, List<ModuleDiagnostic> diagnostics, DomainRegistry domains)
    {
        IReadOnlyList<string> blocks = BlocksOf(DefinitionTypes.Character, domains);
        FieldOrigin? origin = area.Origins?.GetValueOrDefault(AreaCharacters.FieldName);
        using JsonDocument? composed = area.Json is null ? null : JsonDocument.Parse(area.Json.ToJsonString());
        return AreaCharacters.Of(composed?.RootElement ?? area.Raw.Json, area.Raw.Module, area.Raw.File, area.Raw.RootPath, origin, diagnostics)
            .ConvertAll(character => Draft.Of(character, blocks));
    }

    /// <summary>The fields of a <paramref name="type"/> whose own fields are inherited and patched one at a time: its blocks, and a character's registered ones.</summary>
    private static IReadOnlyList<string> BlocksOf(DefinitionType type, DomainRegistry domains) =>
        type == DefinitionTypes.Character ? [.. type.Blocks, .. domains.CharacterCapabilities.Select(capability => capability.Id)] : type.Blocks;

    private static void ApplyPatch(
        RawDefinition rawPatch,
        Dictionary<string, ModuleManifest> manifests,
        Dictionary<string, HashSet<string>> visibleModules,
        Dictionary<(string Type, string Module, string Id), Draft> byKey,
        Dictionary<(string Module, string Id), RawDefinition> seenPatches,
        List<AppliedPatch> appliedPatches,
        List<ModuleDiagnostic> diagnostics,
        DomainRegistry domains)
    {
        Definition? patch = DefinitionReader.Read(rawPatch.Json, rawPatch.Module, rawPatch.File, diagnostics, domains, rawPatch.RootPath);
        if (patch is null)
        {
            return;
        }

        if (!seenPatches.TryAdd((patch.Module, patch.Id), rawPatch))
        {
            RawDefinition existing = seenPatches[(patch.Module, patch.Id)];
            diagnostics.Add(new ModuleDiagnostic(
                "definition.duplicate",
                $"{patch.Module} already has a patch '{patch.Id}' in {existing.File}. Give one of them another ID.",
                patch.Module,
                patch.File,
                patch.DiagnosticPath("$.id")));
            return;
        }

        ModuleKind moduleKind = manifests[patch.Module].Kind;
        if (moduleKind is not (ModuleKind.Extension or ModuleKind.Campaign))
        {
            diagnostics.Add(new ModuleDiagnostic(
                "patch.module",
                $"Only extension and campaign modules can contain patches; '{patch.Module}' is a {ModuleKinds.Name(moduleKind)}.",
                patch.Module,
                patch.File,
                patch.DiagnosticPath("$")));
            return;
        }

        string targetTypeName = patch.Json.GetProperty("target_type").GetString()!;
        string targetText = patch.Json.GetProperty("target").GetString()!;
        int colon = targetText.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0 || colon == targetText.Length - 1)
        {
            diagnostics.Add(new ModuleDiagnostic(
                "patch.target",
                $"'{targetText}' must name a required module's definition as \"module:id\", for example \"classic:standard\".",
                patch.Module,
                patch.File,
                patch.DiagnosticPath("$.target")));
            return;
        }

        string targetModule = targetText[..colon];
        string targetId = targetText[(colon + 1)..];
        if (targetModule == patch.Module)
        {
            diagnostics.Add(new ModuleDiagnostic(
                "patch.target",
                $"'{targetText}' belongs to this module ('{patch.Module}'). Edit that definition directly instead of patching it.",
                patch.Module,
                patch.File,
                patch.DiagnosticPath("$.target")));
            return;
        }

        if (!visibleModules[patch.Module].Contains(targetModule))
        {
            diagnostics.Add(new ModuleDiagnostic(
                "reference.module",
                $"'{targetText}' refers to module '{targetModule}', which '{patch.Module}' does not require. A module can refer only to itself and the modules in its own requires; add {{ \"id\": \"{targetModule}\", \"version\": \"...\" }} to requires.",
                patch.Module,
                patch.File,
                patch.DiagnosticPath("$.target")));
            return;
        }

        if (!byKey.TryGetValue((targetTypeName, targetModule, targetId), out Draft? target))
        {
            List<string> known = byKey.Keys
                .Where(key => key.Type == targetTypeName && key.Module == targetModule)
                .Select(key => key.Id)
                .Order(StringComparer.Ordinal)
                .ToList();
            string list = known.Count == 0
                ? $"'{targetModule}' has no {targetTypeName} definitions."
                : $"{targetTypeName} IDs in '{targetModule}': {string.Join(", ", known)}.";
            diagnostics.Add(new ModuleDiagnostic(
                "reference.not-found",
                $"There is no {targetTypeName} '{targetId}' in module '{targetModule}'. {list}",
                patch.Module,
                patch.File,
                patch.DiagnosticPath("$.target")));
            return;
        }

        target.EnsureMutable();
        FieldOrigin patchOrigin = new(patch.Module, patch.File, patch.RootPath, "$.set", AttributeErrorsToOrigin: true);
        List<string> fields = [];
        JsonObject set = JsonNode.Parse(patch.Json.GetProperty("set").GetRawText())!.AsObject();
        foreach ((string field, JsonNode? value) in FieldsOf(set, target.Blocks))
        {
            fields.Add(field);
            if (value is null)
            {
                Remove(target.Json!, target.Origins!, field);
                target.Removed![field] = patchOrigin;
            }
            else
            {
                Set(target.Json!, target.Blocks, field, value);
                target.Origins![field] = patchOrigin;
                target.Removed!.Remove(field);
            }
        }

        appliedPatches.Add(new AppliedPatch(
            patch.QualifiedId,
            patch.Module,
            patch.File,
            patch.RootPath,
            targetTypeName,
            $"{targetModule}:{targetId}",
            fields));
    }

    private static bool ResolveExtends(
        Draft draft,
        List<Draft> chain,
        Dictionary<string, HashSet<string>> visibleModules,
        Dictionary<(string Type, string Module, string Id), Draft> byKey,
        List<ModuleDiagnostic> diagnostics)
    {
        if (draft.State == ResolveState.Done)
        {
            return true;
        }

        if (draft.State == ResolveState.Failed)
        {
            return false;
        }

        if (!draft.Raw.Json.TryGetProperty("extends", out JsonElement extendsElement))
        {
            draft.State = ResolveState.Done;
            return true;
        }

        List<(string Text, string Path)> parentRefs = [];
        if (extendsElement.ValueKind == JsonValueKind.String)
        {
            string? text = extendsElement.GetString();
            if (string.IsNullOrWhiteSpace(text))
            {
                diagnostics.Add(new ModuleDiagnostic(
                    "definition.field-type",
                    "Expected \"extends\" to name another definition of the same type (\"id\" or \"module:id\"), or an array of them.",
                    draft.Raw.Module,
                    draft.Raw.File,
                    Definition.CombinePath(draft.Raw.RootPath, "$.extends")));
                draft.State = ResolveState.Failed;
                return false;
            }

            parentRefs.Add((text, "$.extends"));
        }
        else if (extendsElement.ValueKind == JsonValueKind.Array && extendsElement.GetArrayLength() > 0)
        {
            int index = 0;
            foreach (JsonElement item in extendsElement.EnumerateArray())
            {
                string itemPath = $"$.extends[{index++}]";
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                {
                    diagnostics.Add(new ModuleDiagnostic(
                        "definition.field-type",
                        "Each entry in \"extends\" must name another definition of the same type (\"id\" or \"module:id\").",
                        draft.Raw.Module,
                        draft.Raw.File,
                        Definition.CombinePath(draft.Raw.RootPath, itemPath)));
                    draft.State = ResolveState.Failed;
                    return false;
                }

                parentRefs.Add((item.GetString()!, itemPath));
            }
        }
        else
        {
            diagnostics.Add(new ModuleDiagnostic(
                "definition.field-type",
                "Expected \"extends\" to name another definition of the same type (\"id\" or \"module:id\"), or a non-empty array of them.",
                draft.Raw.Module,
                draft.Raw.File,
                Definition.CombinePath(draft.Raw.RootPath, "$.extends")));
            draft.State = ResolveState.Failed;
            return false;
        }

        List<Draft> parents = [];
        foreach ((string extendsText, string refPath) in parentRefs)
        {
            int colon = extendsText.IndexOf(':', StringComparison.Ordinal);
            string parentModule = colon < 0 ? draft.Raw.Module : extendsText[..colon];
            string parentId = colon < 0 ? extendsText : extendsText[(colon + 1)..];
            if (!visibleModules[draft.Raw.Module].Contains(parentModule))
            {
                diagnostics.Add(new ModuleDiagnostic(
                    "reference.module",
                    $"'{extendsText}' refers to module '{parentModule}', which '{draft.Raw.Module}' does not require. A module can refer only to itself and the modules in its own requires; add {{ \"id\": \"{parentModule}\", \"version\": \"...\" }} to requires.",
                    draft.Raw.Module,
                    draft.Raw.File,
                    Definition.CombinePath(draft.Raw.RootPath, refPath)));
                draft.State = ResolveState.Failed;
                return false;
            }

            if (!byKey.TryGetValue((draft.Raw.Type.Name, parentModule, parentId), out Draft? parent))
            {
                List<string> known = byKey.Keys
                    .Where(key => key.Type == draft.Raw.Type.Name && key.Module == parentModule)
                    .Select(key => key.Id)
                    .Order(StringComparer.Ordinal)
                    .ToList();
                string list = known.Count == 0
                    ? $"'{parentModule}' has no {draft.Raw.Type.Name} definitions."
                    : $"{draft.Raw.Type.Name} IDs in '{parentModule}': {string.Join(", ", known)}.";
                string hint = colon < 0 ? " To inherit from another module's definition, write module:id." : "";
                diagnostics.Add(new ModuleDiagnostic(
                    "reference.not-found",
                    $"There is no {draft.Raw.Type.Name} '{parentId}' in module '{parentModule}'. {list}{hint}",
                    draft.Raw.Module,
                    draft.Raw.File,
                    Definition.CombinePath(draft.Raw.RootPath, refPath)));
                draft.State = ResolveState.Failed;
                return false;
            }

            if (parent == draft || parent.State == ResolveState.Visiting)
            {
                int start = chain.IndexOf(parent);
                IEnumerable<string> cycle = start >= 0
                    ? chain.Skip(start).Append(draft).Append(parent).Select(Label)
                    : [Label(draft), Label(parent)];
                diagnostics.Add(new ModuleDiagnostic(
                    "definition.extends-cycle",
                    $"\"extends\" forms a cycle ({string.Join(" -> ", cycle)}). Break the inheritance loop.",
                    draft.Raw.Module,
                    draft.Raw.File,
                    Definition.CombinePath(draft.Raw.RootPath, refPath)));
                draft.State = ResolveState.Failed;
                return false;
            }

            parents.Add(parent);
        }

        draft.State = ResolveState.Visiting;
        chain.Add(draft);
        foreach (Draft parent in parents)
        {
            if (!ResolveExtends(parent, chain, visibleModules, byKey, diagnostics))
            {
                chain.RemoveAt(chain.Count - 1);
                draft.State = ResolveState.Failed;
                return false;
            }
        }

        chain.RemoveAt(chain.Count - 1);
        if (draft.Raw.Type.Name == "voxel_kit")
        {
            static int KitResolution(JsonObject json) => json["resolution"]?.GetValue<int>() ?? 16;
            JsonObject firstParentJson = parents[0].Json ?? JsonNode.Parse(parents[0].Raw.Json.GetRawText())!.AsObject();
            int expected = KitResolution(firstParentJson);
            for (int i = 1; i < parents.Count; i++)
            {
                JsonObject parentJson = parents[i].Json ?? JsonNode.Parse(parents[i].Raw.Json.GetRawText())!.AsObject();
                int actual = KitResolution(parentJson);
                if (actual != expected)
                {
                    diagnostics.Add(new ModuleDiagnostic(
                        "voxel_kit.resolution",
                        $"Extended voxel kit '{Label(parents[i])}' has resolution {actual}, but '{Label(parents[0])}' has resolution {expected}. Kits composed with \"extends\" must share one resolution.",
                        draft.Raw.Module,
                        draft.Raw.File,
                        Definition.CombinePath(draft.Raw.RootPath, parentRefs[i].Path)));
                    draft.State = ResolveState.Failed;
                    return false;
                }
            }

            if (draft.Raw.Json.TryGetProperty("resolution", out JsonElement ownRes) && ownRes.ValueKind == JsonValueKind.Number && ownRes.TryGetInt32(out int childRes) && childRes != expected)
            {
                diagnostics.Add(new ModuleDiagnostic(
                    "voxel_kit.resolution",
                    $"voxel_kit resolution {childRes} does not match extended kit '{Label(parents[0])}' (resolution {expected}). Kits composed with \"extends\" must share one resolution.",
                    draft.Raw.Module,
                    draft.Raw.File,
                    Definition.CombinePath(draft.Raw.RootPath, "$.resolution")));
                draft.State = ResolveState.Failed;
                return false;
            }
        }

        Merge(draft, parents);
        draft.State = ResolveState.Done;
        return true;
    }

    private static void Merge(Draft child, IReadOnlyList<Draft> parents)
    {
        JsonObject merged = new();
        Dictionary<string, FieldOrigin> origins = [];
        Dictionary<string, FieldOrigin> removed = [];
        FieldOrigin childOrigin = new(child.Raw.Module, child.Raw.File, child.Raw.RootPath);

        if (child.Raw.Json.TryGetProperty("type", out JsonElement typeElement))
        {
            merged["type"] = JsonNode.Parse(typeElement.GetRawText());
            origins["type"] = childOrigin;
        }

        if (child.Raw.Json.TryGetProperty("id", out JsonElement idElement))
        {
            merged["id"] = JsonNode.Parse(idElement.GetRawText());
            origins["id"] = childOrigin;
        }

        foreach (Draft parent in parents)
        {
            FieldOrigin parentDefaultOrigin = new(parent.Raw.Module, parent.Raw.File, parent.Raw.RootPath);
            JsonObject parentObject = parent.Json ?? JsonNode.Parse(parent.Raw.Json.GetRawText())!.AsObject();
            foreach (KeyValuePair<string, JsonNode?> property in FieldsOf(parentObject, child.Blocks))
            {
                if (property.Key is "type" or "id" or "extends")
                {
                    continue;
                }

                Set(merged, child.Blocks, property.Key, property.Value);
                FieldOrigin inheritedOrigin = parent.Origins is not null && parent.Origins.TryGetValue(property.Key, out FieldOrigin? parentOrigin)
                    ? parentOrigin with { AttributeErrorsToOrigin = false }
                    : parentDefaultOrigin;
                origins[property.Key] = inheritedOrigin;
            }
        }

        JsonObject childObject = child.Json ?? JsonNode.Parse(child.Raw.Json.GetRawText())!.AsObject();
        foreach (KeyValuePair<string, JsonNode?> property in FieldsOf(childObject, child.Blocks))
        {
            if (property.Key is "type" or "id" or "extends")
            {
                continue;
            }

            FieldOrigin ownOrigin = child.Origins is not null && child.Origins.TryGetValue(property.Key, out FieldOrigin? existingOrigin)
                ? existingOrigin
                : childOrigin;
            if (property.Value is null || property.Value.GetValueKind() == JsonValueKind.Null)
            {
                Remove(merged, origins, property.Key);
                removed[property.Key] = ownOrigin;
            }
            else
            {
                Set(merged, child.Blocks, property.Key, property.Value);
                origins[property.Key] = ownOrigin;
            }
        }

        if (child.Removed is not null)
        {
            foreach ((string key, FieldOrigin remover) in child.Removed)
            {
                Remove(merged, origins, key);
                removed[key] = remover;
            }
        }

        child.Json = merged;
        child.Origins = origins;
        child.Removed = removed;
    }

    /// <summary>A definition's fields by path, with each field of a block on its own as <c>block.field</c>.</summary>
    private static IEnumerable<KeyValuePair<string, JsonNode?>> FieldsOf(JsonObject json, IReadOnlyList<string> blocks, string within = "")
    {
        foreach (KeyValuePair<string, JsonNode?> property in json)
        {
            string path = within + property.Key;
            if (blocks.Contains(path) && property.Value is JsonObject { Count: > 0 } block)
            {
                foreach (KeyValuePair<string, JsonNode?> inner in FieldsOf(block, blocks, $"{path}."))
                {
                    yield return inner;
                }
            }
            else
            {
                yield return KeyValuePair.Create(path, property.Value);
            }
        }
    }

    private static void Set(JsonObject json, IReadOnlyList<string> blocks, string path, JsonNode? value)
    {
        string[] names = path.Split('.');
        JsonObject into = json;
        foreach (string block in names[..^1])
        {
            if (into[block] is not JsonObject inner)
            {
                inner = [];
                into[block] = inner;
            }

            into = inner;
        }

        // An empty block adds nothing to one that is already there.
        if (blocks.Contains(path) && value is JsonObject { Count: 0 } && into[names[^1]] is JsonObject)
        {
            return;
        }

        into[names[^1]] = value?.DeepClone();
    }

    private static void Remove(JsonObject json, Dictionary<string, FieldOrigin> origins, string path)
    {
        string[] names = path.Split('.');
        JsonObject? from = json;
        foreach (string block in names[..^1])
        {
            from = from?[block] as JsonObject;
        }

        from?.Remove(names[^1]);
        foreach (string gone in origins.Keys.Where(key => key == path || key.StartsWith($"{path}.", StringComparison.Ordinal)).ToList())
        {
            origins.Remove(gone);
        }
    }

    private static string Label(Draft draft) =>
        string.IsNullOrEmpty(draft.Id) ? $"{draft.Raw.Module}:({draft.Raw.RootPath})" : $"{draft.Raw.Module}:{draft.Id}";

    private enum ResolveState
    {
        Unvisited,
        Visiting,
        Done,
        Failed,
    }

    private sealed class Draft(RawDefinition raw, string? id, IReadOnlyList<string> blocks)
    {
        public RawDefinition Raw { get; } = raw;

        public string? Id { get; } = id;

        public IReadOnlyList<string> Blocks { get; } = blocks;

        /// <summary>Whether an area writes it (<see cref="AreaCharacters"/>), which gives it the area's ID before its own.</summary>
        public bool InArea { get; private init; }

        public static Draft Of(WrittenCharacter character, IReadOnlyList<string> blocks)
        {
            Draft draft = new(character.Raw, character.Raw.Json.GetProperty("id").GetString(), blocks) { InArea = true };
            if (character.Origins is not null)
            {
                draft.EnsureMutable();
                foreach ((string field, FieldOrigin origin) in character.Origins)
                {
                    draft.Origins![field] = origin;
                }
            }

            return draft;
        }

        public ResolveState State { get; set; }

        public JsonObject? Json { get; set; }

        public Dictionary<string, FieldOrigin>? Origins { get; set; }

        public Dictionary<string, FieldOrigin>? Removed { get; set; }

        public void EnsureMutable()
        {
            if (Json is not null)
            {
                return;
            }

            Json = JsonNode.Parse(Raw.Json.GetRawText())!.AsObject();
            Origins = [];
            Removed = [];
            FieldOrigin ownOrigin = new(Raw.Module, Raw.File, Raw.RootPath);
            foreach (KeyValuePair<string, JsonNode?> property in FieldsOf(Json, Blocks))
            {
                Origins[property.Key] = ownOrigin;
            }
        }
    }
}
