using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>
/// Checks every behavior attachment the loaded definitions write, once scripts have loaded (behavior
/// declarations come from the declaring modules' manifests, so a packed module without TypeScript
/// still checks): <c>area.objects[i].behaviors</c>, a generator's <c>emit.objects.&lt;feature&gt;.behaviors</c> and the
/// <c>behaviors</c> of any <c>spawn_object</c> operation. A behavior must be declared, attach to
/// board objects, belong to the attaching module or one it requires, and its config must match the
/// declaration, down to <c>behaviors[j].config.&lt;field&gt;</c>.
/// </summary>
public static class BehaviorAttachmentChecks
{
    public static void Check(RuleSet rules, IEnumerable<Definition> definitions, List<ModuleDiagnostic> diagnostics)
    {
        ScriptSet? scripts = rules.Scripts;
        Dictionary<string, HashSet<string>> visibleByModule = new(StringComparer.Ordinal);
        foreach (LoadedModule loaded in rules.Modules)
        {
            HashSet<string> visible = new(StringComparer.Ordinal) { loaded.Manifest.Id };
            visible.UnionWith(loaded.Manifest.Requires.Select(requirement => requirement.Id));
            visibleByModule[loaded.Manifest.Id] = visible;
        }

        foreach (Definition definition in definitions)
        {
            visibleByModule.TryGetValue(definition.Module, out HashSet<string>? visible);
            if (definition.Type.Name == DefinitionTypes.Area.Name
                && definition.Json.TryGetProperty("objects", out JsonElement objects)
                && objects.ValueKind == JsonValueKind.Array)
            {
                int index = 0;
                foreach (JsonElement obj in objects.EnumerateArray())
                {
                    if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty("behaviors", out JsonElement list))
                    {
                        Read(definition, list, $"$.objects[{index}].behaviors", scripts, visible, diagnostics);
                    }

                    index++;
                }
            }

            if (definition.Type.Name == DefinitionTypes.Generator.Name
                && definition.Json.TryGetProperty("emit", out JsonElement emit)
                && emit.ValueKind == JsonValueKind.Object
                && emit.TryGetProperty("objects", out JsonElement emitted)
                && emitted.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty feature in emitted.EnumerateObject())
                {
                    if (feature.Value.ValueKind == JsonValueKind.Object && feature.Value.TryGetProperty("behaviors", out JsonElement list))
                    {
                        Read(definition, list, $"$.emit.objects.{feature.Name}.behaviors", scripts, visible, diagnostics);
                    }
                }
            }

            WalkOperations(definition, definition.Json, "$", scripts, visible, diagnostics);
        }
    }

    /// <summary>Finds <c>{ "op": "spawn_object", "behaviors": [...] }</c> anywhere in a definition, such as an event's operations.</summary>
    private static void WalkOperations(Definition definition, JsonElement json, string path, ScriptSet? scripts, HashSet<string>? visible, List<ModuleDiagnostic> diagnostics)
    {
        if (json.ValueKind == JsonValueKind.Object)
        {
            if (json.TryGetProperty("op", out JsonElement op)
                && op.ValueKind == JsonValueKind.String
                && op.GetString() == "spawn_object"
                && json.TryGetProperty("behaviors", out JsonElement list))
            {
                Read(definition, list, $"{path}.behaviors", scripts, visible, diagnostics);
            }

            foreach (JsonProperty property in json.EnumerateObject())
            {
                if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    WalkOperations(definition, property.Value, $"{path}.{property.Name}", scripts, visible, diagnostics);
                }
            }
        }
        else if (json.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement item in json.EnumerateArray())
            {
                WalkOperations(definition, item, $"{path}[{index++}]", scripts, visible, diagnostics);
            }
        }
    }

    private static void Read(Definition definition, JsonElement list, string path, ScriptSet? scripts, HashSet<string>? visible, List<ModuleDiagnostic> diagnostics)
    {
        BehaviorAttachments.Read(
            list,
            path,
            ScriptBehavior.BoardObjectOwner,
            id => scripts?.FindBehavior(id),
            visible,
            (at, message) =>
            {
                (string module, string file, string jsonPath) = definition.DiagnosticLocation(at);
                diagnostics.Add(new ModuleDiagnostic("behavior.attachment", $"{definition.QualifiedId} {at}: {message}", module, file, jsonPath));
            });
    }
}
