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
        HashSet<string> verbs = new(CampaignRunner.HostVerbs, StringComparer.Ordinal);
        verbs.UnionWith(rules.Domains.Commands.Select(command => command.Verb));
        verbs.UnionWith(rules.Scripts.Modules.SelectMany(module => module.Commands));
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
            else if (!sources.Contains(source) || source == "panels")
            {
                diagnostics.Add(Problem(panel, "panel.source", "$.source", $"No registered domain projects '{source}'. A panel reads one of {string.Join(", ", sources.Where(key => key != "panels").Order())}, or \"{Panels.ScriptsSource}\" (`tales schema domains` lists each domain's)."));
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
                    diagnostics.Add(Problem(panel, "panel.command", path, $"No command has the verb '{verb}'. A panel sends a command a domain registers (`tales schema domains`), one of a loaded module's script commands, or one of the game's own: {CampaignRunner.CommandList}."));
                }
            }

            foreach ((JsonElement grid, string gridPath) in Grids(panel.Json.GetProperty("body"), "$.body"))
            {
                if (!grid.TryGetProperty("place", out JsonElement place))
                {
                    continue;
                }

                if (!grid.TryGetProperty("pick", out _))
                {
                    diagnostics.Add(Problem(panel, "panel.place", gridPath + ".pick", "A grid with place has a pick: a cell is picked before it is placed."));
                }
                else if (place.TryGetProperty("command", out JsonElement placeCommand) && !placeCommand.GetString()!.Contains("{from.", StringComparison.Ordinal))
                {
                    diagnostics.Add(Problem(panel, "panel.place", gridPath + ".place.command", $"A grid's place command \"{placeCommand.GetString()}\" doesn't read {{from.…}}: it says which picked cell moves."));
                }
            }
        }
    }

    /// <summary>Every grid among a panel body's controls, with its JSON path.</summary>
    private static IEnumerable<(JsonElement Grid, string Path)> Grids(JsonElement node, string path)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement item in node.EnumerateArray())
            {
                foreach ((JsonElement, string) grid in Grids(item, $"{path}[{index}]"))
                {
                    yield return grid;
                }

                index++;
            }
        }
        else if (node.ValueKind == JsonValueKind.Object)
        {
            if (node.TryGetProperty("kind", out JsonElement kind) && kind.GetString() == "grid")
            {
                yield return (node, path);
            }

            foreach (JsonProperty property in node.EnumerateObject())
            {
                if (property.Name is "body" or "tabs")
                {
                    foreach ((JsonElement, string) grid in Grids(property.Value, $"{path}.{property.Name}"))
                    {
                        yield return grid;
                    }
                }
            }
        }
    }

    private static ModuleDiagnostic Problem(Definition panel, string rule, string path, string message) =>
        new(rule, message, panel.Module, panel.File, panel.RootPath == "$" ? path : panel.RootPath + path[1..]);
}
