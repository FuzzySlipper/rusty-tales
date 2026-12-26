using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Generation;

/// <summary>
/// Expands areas that name a generator and a fixed seed (<c>"generate"</c>)
/// while a module set loads: the generator's area, with the area's own fields
/// written over it, becomes the area definition. Diagnostics name the area's
/// file and its <c>$.generate</c>.
/// </summary>
internal static class LoadExpansion
{
    private static readonly string[] GenerateFields = ["generator", "seed", "instance", "params"];

    public static List<Definition> Expand(IReadOnlyList<LoadedModule> modules, IReadOnlyList<Definition> definitions, IReadOnlyList<PendingArea> pending, List<ModuleDiagnostic> diagnostics, DomainRegistry domains)
    {
        // The rules without the generated areas, to run generators with. Their
        // problems (such as references to an area not made yet) are dropped:
        // the full build afterwards reports whatever is really wrong.
        RuleSet rules = RuleSetBuilder.Build(modules, definitions, [], domains, readFiles: false);
        List<Definition> expanded = [];
        foreach (PendingArea area in pending)
        {
            Expand(rules, area, expanded, diagnostics);
        }

        return expanded;
    }

    private static void Expand(RuleSet rules, PendingArea area, List<Definition> expanded, List<ModuleDiagnostic> diagnostics)
    {
        string id = area.Json["id"]?.GetValue<string>() ?? "";
        string at = Path(area.RootPath, "$.generate");
        if (area.Json["generate"] is not JsonObject generate)
        {
            diagnostics.Add(new ModuleDiagnostic("area.generate", "generate is { \"generator\", \"seed\", \"instance\"?, \"params\"? }.", area.Module, area.File, at));
            return;
        }

        int before = diagnostics.Count;
        foreach (string field in generate.Select(entry => entry.Key).Where(field => !GenerateFields.Contains(field)))
        {
            Problem(area, $"$.generate.{field}", $"'{field}' is not a field of generate. Fields: {string.Join(", ", GenerateFields)}.");
        }

        string? reference = Text(generate, "generator");
        ulong seed = 0;
        if (reference is null)
        {
            Problem(area, "$.generate.generator", "Name the generator, as \"id\" or \"module:id\".");
        }

        if (generate["seed"] is not JsonValue seedValue || !seedValue.TryGetValue(out seed))
        {
            Problem(area, "$.generate.seed", "seed is a whole number of 0 or more, such as 7.");
        }

        string instance = generate.ContainsKey("instance") ? Text(generate, "instance") ?? "" : GenRequest.DefaultInstance;
        if (!GeneratedAreas.IsValidInstance(instance))
        {
            Problem(area, "$.generate.instance", $"instance is a key of {GeneratedAreas.InstanceFormat}.");
        }

        Dictionary<string, decimal> parameters = new(StringComparer.Ordinal);
        if (generate["params"] is JsonObject given)
        {
            foreach ((string name, JsonNode? value) in given)
            {
                if (value is JsonValue number && number.TryGetValue(out decimal parsed))
                {
                    parameters[name] = parsed;
                }
                else
                {
                    Problem(area, $"$.generate.params.{name}", "A parameter's value is a number.");
                }
            }
        }
        else if (generate.ContainsKey("params"))
        {
            Problem(area, "$.generate.params", "params maps parameter names to numbers, such as { \"depth\": 2 }.");
        }

        Definition? generator = null;
        if (reference is not null)
        {
            generator = rules.Find(DefinitionTypes.Generator, reference.Contains(':') ? reference : $"{area.Module}:{reference}", out string? missing);
            if (generator is null)
            {
                Problem(area, "$.generate.generator", missing!);
            }
        }

        if (generator is not null && !rules.VisibleModules[area.Module].Contains(generator.Module))
        {
            Problem(area, "$.generate.generator", $"Module '{area.Module}' doesn't require '{generator.Module}', so it can't use its generator {generator.QualifiedId}. Add it to \"requires\".");
        }

        if (generator is not null)
        {
            HashSet<string> declared = generator.Json.TryGetProperty("params", out JsonElement known)
                ? known.EnumerateObject().Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal)
                : [];
            foreach (string name in parameters.Keys.Where(name => !declared.Contains(name)))
            {
                string list = declared.Count == 0 ? "It declares none." : $"It declares: {string.Join(", ", declared.Order(StringComparer.Ordinal))}.";
                Problem(area, $"$.generate.params.{name}", $"'{name}' is not a parameter of {generator.QualifiedId}. {list}");
            }
        }

        if (diagnostics.Count > before || generator is null)
        {
            return;
        }

        JsonObject emitted;
        JsonObject? emittedTactics;
        try
        {
            GenResult result = GeneratorRunner.Run(rules, new GenRequest(generator, seed, instance, parameters), DeterministicRandom.Shared);
            emitted = GenEmitter.Area(generator, result.Canvas, id, rules);
            emittedTactics = GenEmitter.Tactics(generator, result.Canvas, id, area.Module);
        }
        catch (Exception exception) when (exception is RuleFailure or ArgumentException or KeyNotFoundException)
        {
            string message = exception is RuleFailure failure ? failure.Diagnostic.Message : exception.Message;
            Problem(area, "$.generate", $"Generator {generator.QualifiedId} couldn't make this area (seed {seed}, instance '{instance}'): {message}");
            return;
        }

        Merge(emitted, area.Json, ["generate"]);
        int read = diagnostics.Count;
        using JsonDocument document = JsonDocument.Parse(emitted.ToJsonString());
        Definition? definition = DefinitionReader.Read(document.RootElement, area.Module, area.File, diagnostics, rules.Domains, area.RootPath, area.Origins, area.Removed);
        Said(read, "In the area");

        if (definition is not null)
        {
            expanded.Add(definition);
            int readPeople = diagnostics.Count;
            expanded.AddRange(DefinitionComposer.ReadWritten(
                AreaCharacters.Of(definition.Json, area.Module, area.File, area.RootPath, area.Origins?.GetValueOrDefault(AreaCharacters.FieldName), diagnostics), rules, diagnostics));
            Said(readPeople, "In the people");
        }

        if (emittedTactics is not null)
        {
            int readTactics = diagnostics.Count;
            using JsonDocument tacticsDoc = JsonDocument.Parse(emittedTactics.ToJsonString());
            Definition? tactics = DefinitionReader.Read(tacticsDoc.RootElement, area.Module, area.File, diagnostics, rules.Domains, area.RootPath);
            Said(readTactics, "In the tactics");

            if (tactics is not null)
            {
                expanded.Add(tactics);
            }
        }

        void Said(int from, string where)
        {
            for (int index = from; index < diagnostics.Count; index++)
            {
                ModuleDiagnostic problem = diagnostics[index];
                diagnostics[index] = problem with { Message = $"{where} {generator.QualifiedId} generates for it (seed {seed}, instance '{instance}'): {problem.Message}" };
            }
        }

        void Problem(PendingArea owner, string path, string message) =>
            diagnostics.Add(new ModuleDiagnostic("area.generate", message, owner.Module, owner.File, Path(owner.RootPath, path)));
    }

    /// <summary>
    /// Writes the authored area's fields over the generated one: entries and
    /// cells by name and position, everything else whole, except the fields
    /// in <paramref name="skip"/>.
    /// </summary>
    internal static void Merge(JsonObject generated, JsonObject authored, IReadOnlyCollection<string> skip)
    {
        foreach ((string field, JsonNode? value) in authored)
        {
            if (skip.Contains(field))
            {
                continue;
            }

            if (field == "entries" && value is JsonObject entries && generated["entries"] is JsonObject made)
            {
                foreach ((string name, JsonNode? entry) in entries)
                {
                    made[name] = entry?.DeepClone();
                }
            }
            else if (field == "cells" && value is JsonArray cells && generated["cells"] is JsonArray madeCells)
            {
                foreach (JsonNode? cell in cells)
                {
                    JsonObject? same = madeCells.OfType<JsonObject>().FirstOrDefault(made => JsonNode.DeepEquals(made["at"], cell?["at"]));
                    if (same is null || cell is not JsonObject fields)
                    {
                        madeCells.Add(cell?.DeepClone());
                        continue;
                    }

                    foreach ((string name, JsonNode? fieldValue) in fields)
                    {
                        same[name] = fieldValue?.DeepClone();
                    }
                }
            }
            else
            {
                generated[field] = value?.DeepClone();
            }
        }
    }

    private static string? Text(JsonObject json, string field) =>
        json[field] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static string Path(string rootPath, string localPath) => rootPath == "$" ? localPath : rootPath + localPath[1..];
}
