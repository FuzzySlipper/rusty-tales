using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>
/// Module UI panels (<see cref="Panels"/>): the <c>panel</c> definition type,
/// the check that each panel reads a projection key there is and sends only
/// commands there are, and the <c>panels</c> projection slice the Game's DOM
/// draws them from.
/// </summary>
public sealed class PanelsDomain : ITalesDomain
{
    public string Id => "panels";

    public string Description => "Module UI panels: declared views over a projection slice whose every button is a command line.";

    public void Register(DomainRegistration domain)
    {
        domain.DefinitionType(Panels.Type);
        domain.ProjectionSlice(new ProjectionSlice("panels", context => Project(context.Definitions)));
    }

    /// <summary>Every loaded panel, as the DOM draws it: its declaration, named <c>module:id</c>.</summary>
    private static JsonNode? Project(IDefinitionLookup definitions)
    {
        IReadOnlyList<IDefinition> panels = definitions.OfType(Panels.Type.Name);
        if (panels.Count == 0)
        {
            return null;
        }

        return new JsonArray(panels.Select(panel =>
        {
            JsonObject json = JsonNode.Parse(panel.Json.GetRawText())!.AsObject();
            json.Remove("type");
            json["id"] = panel.QualifiedId;
            json["module"] = panel.Module;
            return (JsonNode)json;
        }).ToArray());
    }

    /// <summary>
    /// Checks every panel against the loaded set once its scripts have loaded:
    /// its source is a projection key a domain registers (or its module's script
    /// state), and every command it sends starts with a verb a domain, a script
    /// or the game takes.
    /// </summary>
    public static void Check(RuleSet rules, List<ModuleDiagnostic> diagnostics)
    {
        HashSet<string> sources = rules.Domains.Slices.Select(slice => slice.Key).ToHashSet(StringComparer.Ordinal);
        HashSet<string> verbs = new(CampaignRunner.HostVerbsFor(rules.Domains), StringComparer.Ordinal);
        verbs.UnionWith(rules.Scripts.Modules.SelectMany(module => module.Commands));
        Dictionary<string, HashSet<string>> privateScriptFields = rules.Scripts.Modules
            .ToDictionary(
                module => module.Id,
                module => module.Declared.State.Where(f => f.Private).Select(f => f.Name).ToHashSet(StringComparer.Ordinal),
                StringComparer.Ordinal);
        foreach (Definition panel in rules.OfType(Panels.Type))
        {
            string source = panel.Json.GetProperty("source").GetString()!;
            if (source == Panels.ScriptsSource)
            {
                if (rules.Scripts.Modules.All(module => module.Id != panel.Module))
                {
                    diagnostics.Add(Problem(panel, "panel.source", "$.source", $"source \"{Panels.ScriptsSource}\" reads the module's own script state, but {panel.Module} has no scripts (\"scripts\" in module.json)."));
                }
            }
            else if (source.StartsWith(Panels.ViewSourcePrefix, StringComparison.Ordinal))
            {
                string viewRef = source[Panels.ViewSourcePrefix.Length..];
                int colon = viewRef.IndexOf(':', StringComparison.Ordinal);
                string targetMod = colon > 0 ? viewRef[..colon] : panel.Module;
                string viewName = colon > 0 ? viewRef[(colon + 1)..] : viewRef;
                LoadedModule? panelOwner = rules.Modules.FirstOrDefault(m => m.Manifest.Id == panel.Module);
                bool visible = targetMod == panel.Module || (panelOwner is not null && panelOwner.Requires.Any(r => r.Id == targetMod));
                if (string.IsNullOrWhiteSpace(viewName) || (colon == 0))
                {
                    diagnostics.Add(Problem(panel, "panel.source", "$.source", $"source \"{source}\" must name a script project() view as \"view:<name>\" or \"view:<module>:<name>\"."));
                }
                else if (!visible)
                {
                    diagnostics.Add(Problem(panel, "panel.source", "$.source", $"source \"{source}\" refers to module '{targetMod}', which '{panel.Module}' does not directly require."));
                }
                else if (!rules.Scripts.HasView(targetMod, viewName))
                {
                    ModuleScriptsLoaded? loadedTarget = rules.Scripts.FindModule(targetMod);
                    string known = loadedTarget is null || loadedTarget.ViewOrder.Count == 0
                        ? "none"
                        : string.Join(", ", loadedTarget.ViewOrder);
                    diagnostics.Add(Problem(panel, "panel.source", "$.source", $"Module '{targetMod}' has no project(\"{viewName}\", ...) view. Views in '{targetMod}': {known}."));
                }
            }
            else if (!sources.Contains(source) || source is "panels" or "views")
            {
                diagnostics.Add(Problem(panel, "panel.source", "$.source", $"No registered domain projects '{source}'. A panel reads one of {string.Join(", ", sources.Where(key => key is not ("panels" or "views")).Order())}, \"{Panels.ScriptsSource}\", or \"{Panels.ViewSourcePrefix}<name>\" (`tales schema domains` and `tales schema scripts`)."));
            }

            foreach ((string path, string command) in Panels.Commands(panel.Json))
            {
                string? verb = Panels.VerbOf(command);
                if (verb is null)
                {
                    diagnostics.Add(Problem(panel, "panel.command", path, $"The command \"{command}\" starts with a binding; it starts with its verb, such as \"withdraw {{number}}\"."));
                }
                else if (!verbs.Contains(verb))
                {
                    diagnostics.Add(Problem(panel, "panel.command", path, $"No command has the verb '{verb}'. A panel sends a command a domain registers (`tales schema domains`), one of a loaded module's script commands, or one of the game's own: {CampaignRunner.CommandListFor(rules.Domains)}."));
                }
            }

            foreach ((string path, string icon) in Panels.ActionIcons(panel.Json))
            {
                if (icon.Contains('{', StringComparison.Ordinal))
                {
                    continue;
                }

                string qualified = icon.Contains(':', StringComparison.Ordinal) ? icon : $"{panel.Module}:{icon}";
                Definition? asset = rules.Find(DefinitionTypes.Asset, qualified, out string? problem);
                if (asset is null)
                {
                    diagnostics.Add(Problem(panel, "panel.icon", path, problem ?? $"No asset '{qualified}' is loaded for action icon."));
                }
                else if (Media.Problem("picture", asset) is string mediaProblem)
                {
                    diagnostics.Add(Problem(panel, "panel.icon", path, $"Action icon '{asset.QualifiedId}' cannot fill a picture slot: {mediaProblem}"));
                }
            }

            foreach ((JsonElement control, string controlPath) in Controls(panel.Json.GetProperty("body"), "$.body"))
            {
                string kind = control.GetProperty("kind").GetString()!;
                if (kind == "grid")
                {
                    if (control.TryGetProperty("backdrop", out JsonElement backdropEl)
                        && backdropEl.ValueKind == JsonValueKind.String
                        && backdropEl.GetString() is string backdropId
                        && !string.IsNullOrWhiteSpace(backdropId)
                        && !backdropId.Contains('{', StringComparison.Ordinal))
                    {
                        string qualifiedBackdrop = backdropId.Contains(':', StringComparison.Ordinal) ? backdropId : $"{panel.Module}:{backdropId}";
                        Definition? backdropAsset = rules.Find(DefinitionTypes.Asset, qualifiedBackdrop, out string? backdropProblem);
                        if (backdropAsset is null)
                        {
                            diagnostics.Add(Problem(panel, "panel.icon", controlPath + ".backdrop", backdropProblem ?? $"No asset '{qualifiedBackdrop}' is loaded for grid backdrop."));
                        }
                        else if (Media.Problem("picture", backdropAsset) is string mediaProblem)
                        {
                            diagnostics.Add(Problem(panel, "panel.icon", controlPath + ".backdrop", $"Grid backdrop '{backdropAsset.QualifiedId}' cannot fill a picture slot: {mediaProblem}"));
                        }
                    }

                    if (!control.TryGetProperty("place", out JsonElement place))
                    {
                        continue;
                    }

                    if (!control.TryGetProperty("pick", out _))
                    {
                        diagnostics.Add(Problem(panel, "panel.place", controlPath + ".pick", "A grid with place has a pick: a cell is picked before it is placed."));
                    }
                    else if (place.TryGetProperty("command", out JsonElement placeCommand) && !placeCommand.GetString()!.Contains("{from.", StringComparison.Ordinal))
                    {
                        diagnostics.Add(Problem(panel, "panel.place", controlPath + ".place.command", $"A grid's place command \"{placeCommand.GetString()}\" doesn't read {{from.…}}: it says which picked cell moves."));
                    }
                }
                else if (kind == "list")
                {
                    bool hasLabel = control.TryGetProperty("label", out JsonElement labelEl) && labelEl.ValueKind == JsonValueKind.String;
                    bool hasBody = control.TryGetProperty("body", out JsonElement bodyEl) && bodyEl.ValueKind == JsonValueKind.Array && bodyEl.GetArrayLength() > 0;
                    if (!hasLabel && !hasBody)
                    {
                        diagnostics.Add(Problem(panel, "panel.list", controlPath, "A list control needs either \"label\" or a non-empty \"body\" of nested row controls."));
                    }
                }
                else if (kind == "tabs")
                {
                    bool hasStatic = control.TryGetProperty("tabs", out JsonElement staticTabs) && staticTabs.ValueKind == JsonValueKind.Array && staticTabs.GetArrayLength() > 0;
                    bool hasDynamic = control.TryGetProperty("items", out _);
                    if (!hasStatic && !hasDynamic)
                    {
                        diagnostics.Add(Problem(panel, "panel.tabs", controlPath, "A tabs control needs either static \"tabs\" or dynamic \"items\" (with \"title\" and \"body\")."));
                    }
                    else if (hasDynamic)
                    {
                        if (!control.TryGetProperty("title", out _))
                        {
                            diagnostics.Add(Problem(panel, "panel.tabs", controlPath + ".title", "A dynamic tabs control with \"items\" needs a \"title\" template."));
                        }

                        if (!control.TryGetProperty("body", out _))
                        {
                            diagnostics.Add(Problem(panel, "panel.tabs", controlPath + ".body", "A dynamic tabs control with \"items\" needs a \"body\" of controls."));
                        }
                    }
                }
            }
            CheckPrivateBindings(panel, source == Panels.ScriptsSource, privateScriptFields, diagnostics);
        }
    }

    private static readonly HashSet<string> DirectPathFields = new(StringComparer.Ordinal)
    {
        "when",
        "enabled",
        "value",
        "max",
        "picture",
        "items",
        "cells",
        "shapes",
        "options",
        "remember_by",
    };

    private static readonly HashSet<string> ItemScopedControlFields = new(StringComparer.Ordinal)
    {
        "label",
        "detail",
        "tip",
        "picture",
        "badges",
        "actions",
        "body",
        "draggable",
        "row",
        "col",
        "empty",
        "meter",
        "tone",
        "place",
        "text",
        "title",
        "id",
    };

    private static void CheckPrivateBindings(
        Definition panel,
        bool isScriptsSource,
        Dictionary<string, HashSet<string>> privateFieldsByModule,
        List<ModuleDiagnostic> diagnostics)
    {
        if (privateFieldsByModule.Values.All(set => set.Count == 0))
        {
            return;
        }

        privateFieldsByModule.TryGetValue(panel.Module, out HashSet<string>? ownPrivate);
        WalkPrivateBindings(panel.Json, "$", inItemScope: false);

        void WalkPrivateBindings(JsonElement node, string path, bool inItemScope)
        {
            if (node.ValueKind == JsonValueKind.Array)
            {
                int idx = 0;
                foreach (JsonElement item in node.EnumerateArray())
                {
                    WalkPrivateBindings(item, $"{path}[{idx++}]", inItemScope);
                }

                return;
            }

            if (node.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            string? kind = node.TryGetProperty("kind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String
                ? kindEl.GetString()
                : null;
            bool introducesItemScope = kind is "list" or "grid" or "choice"
                || (kind == "tabs" && node.TryGetProperty("items", out _));

            foreach (JsonProperty property in node.EnumerateObject())
            {
                string propPath = $"{path}.{property.Name}";
                bool childItemScope = inItemScope || (introducesItemScope && ItemScopedControlFields.Contains(property.Name));

                if (property.Value.ValueKind == JsonValueKind.String)
                {
                    string text = property.Value.GetString()!;
                    if (property.Name == "meter" || DirectPathFields.Contains(property.Name))
                    {
                        CheckBindingExpression(text, propPath, childItemScope);
                    }

                    if (text.Contains('{', StringComparison.Ordinal))
                    {
                        foreach (System.Text.RegularExpressions.Match match in Panels.Binding().Matches(text))
                        {
                            CheckBindingExpression(match.Groups[1].Value, propPath, childItemScope);
                        }
                    }
                }
                else
                {
                    WalkPrivateBindings(property.Value, propPath, childItemScope);
                }
            }
        }

        void CheckBindingExpression(string rawExpr, string atPath, bool inItemScope)
        {
            string expr = rawExpr.Trim();
            if (expr.StartsWith('!'))
            {
                expr = expr[1..].TrimStart();
            }

            if (expr.Length == 0)
            {
                return;
            }

            if (expr.StartsWith("$scripts.", StringComparison.Ordinal))
            {
                string[] parts = expr["$scripts.".Length..].Split('.', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2
                    && privateFieldsByModule.TryGetValue(parts[0], out HashSet<string>? targetPrivate)
                    && targetPrivate.Contains(parts[1]))
                {
                    diagnostics.Add(Problem(
                        panel,
                        "panel.private-state",
                        atPath,
                        $"Panel '{panel.QualifiedId}' binds private script state field '{parts[1]}' of module '{parts[0]}' via '{rawExpr}'. Private state fields are excluded from the \"scripts\" projection slice; remove \"private\": true or expose a chosen view with project() and \"source\": \"view:<name>\"."));
                }

                return;
            }

            if (!isScriptsSource || ownPrivate is null || ownPrivate.Count == 0)
            {
                return;
            }

            bool explicitRoot = expr.StartsWith("$.", StringComparison.Ordinal);
            if (!explicitRoot && inItemScope)
            {
                return;
            }

            string candidate = explicitRoot ? expr[2..] : expr;
            int dot = candidate.IndexOf('.', StringComparison.Ordinal);
            string fieldName = dot >= 0 ? candidate[..dot] : candidate;
            if (ownPrivate.Contains(fieldName))
            {
                diagnostics.Add(Problem(
                    panel,
                    "panel.private-state",
                    atPath,
                    $"Panel '{panel.QualifiedId}' with source \"scripts\" binds private script state field '{fieldName}' of module '{panel.Module}' at {atPath}. Private state fields are excluded from the \"scripts\" projection slice; remove \"private\": true or expose a chosen view with project() and \"source\": \"view:<name>\"."));
            }
        }
    }

    /// <summary>Every control among a panel body's controls (including inside sections, tabs, and list row bodies), with its JSON path.</summary>
    private static IEnumerable<(JsonElement Control, string Path)> Controls(JsonElement node, string path)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement item in node.EnumerateArray())
            {
                foreach ((JsonElement, string) inner in Controls(item, $"{path}[{index}]"))
                {
                    yield return inner;
                }

                index++;
            }
        }
        else if (node.ValueKind == JsonValueKind.Object)
        {
            if (node.TryGetProperty("kind", out JsonElement kind) && kind.ValueKind == JsonValueKind.String)
            {
                yield return (node, path);
            }

            foreach (JsonProperty property in node.EnumerateObject())
            {
                if (property.Name is "body" or "tabs")
                {
                    foreach ((JsonElement, string) inner in Controls(property.Value, $"{path}.{property.Name}"))
                    {
                        yield return inner;
                    }
                }
            }
        }
    }

    private static ModuleDiagnostic Problem(Definition panel, string rule, string path, string message) =>
        new(rule, message, panel.Module, panel.File, panel.RootPath == "$" ? path : panel.RootPath + path[1..]);
}
