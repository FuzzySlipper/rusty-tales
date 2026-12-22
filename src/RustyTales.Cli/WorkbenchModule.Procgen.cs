using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine.Testing;
using RustyTales.Core;
using RustyTales.Core.Authoring;
using RustyTales.Core.Definitions;
using RustyTales.Core.Generation;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Generation;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using static RustyTales.Cli.WorkbenchServer;

namespace RustyTales.Cli;

/// <summary>
/// The procgen view's API: the module's generators, a traced run (with
/// unwritten changes) and writing changes back. It runs the Core generator
/// and the edit and check code <c>tales gen</c> uses, and every answer
/// carries the matching <c>tales gen</c> command.
/// </summary>
internal sealed partial class WorkbenchModule
{
    private void HandleProcgen(HttpListenerRequest request, HttpListenerResponse response, string path)
    {
        string method = request.HttpMethod.ToUpperInvariant();
        if (path == "/api/procgen" && method == "GET")
        {
            WriteProcgenList(response);
            return;
        }

        if (method != "POST" || path is not ("/api/procgen/run" or "/api/procgen/save"))
        {
            WriteJson(response, 404, new { ok = false, error = $"Unknown procgen request {method} {path}. GET /api/procgen lists generators; POST /api/procgen/run and /api/procgen/save take {{ generator, seed, instance, params, edits }}." });
            return;
        }

        JsonObject? body = ReadJsonBody(request);
        if (body is null || Str(body, "generator") is not string name)
        {
            WriteJson(response, 400, new { ok = false, error = "Expected a JSON object with \"generator\", and \"edits\" as [\"<path>=<value>\", ...]." });
            return;
        }

        List<GenEdit> edits;
        try
        {
            edits = (body["edits"] as JsonArray ?? []).Select(edit => GenEdit.Parse(edit!.GetValue<string>())).ToList();
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            WriteJson(response, 400, new { ok = false, error = exception.Message });
            return;
        }

        (ModuleSet set, _) = Snapshot();
        Definition? generator = set.Rules?.Find(DefinitionTypes.Generator, name, out _);
        if (generator is null)
        {
            WriteJson(response, 404, new { ok = false, error = $"No generator '{name}' in {Id}; GET /api/procgen lists them." });
            return;
        }

        string module = Path.GetRelativePath(Environment.CurrentDirectory, _modulePath).Replace('\\', '/');
        GenCommand.Edited? edited = null;
        if (edits.Count > 0)
        {
            try
            {
                using EngineTestHost host = EngineTestHost.Create();
                (set, edited) = host.Call(engine => GenCommand.Edit(set, generator, edits, _modulePath, _searchDirectories, new EngineContainerOpener(engine.Content)));
            }
            catch (ArgumentException exception)
            {
                WriteJson(response, 400, new { ok = false, error = exception.Message });
                return;
            }

            if (set.Rules is null || !set.IsValid)
            {
                WriteJson(response, 200, new
                {
                    ok = false,
                    error = "The module doesn't load with these changes.",
                    diagnostics = set.Diagnostics.Select(DiagnosticJson),
                });
                return;
            }

            generator = set.Rules.Find(DefinitionTypes.Generator, generator.QualifiedId, out _)!;
        }

        if (path == "/api/procgen/save")
        {
            if (edited is null)
            {
                WriteJson(response, 400, new { ok = false, error = "No changes to write." });
                return;
            }

            GenCommand.SetResult result = GenCommand.Written(set, edited, edits, _modulePath, Environment.CurrentDirectory);
            Reload();
            WriteJson(response, 200, new
            {
                ok = true,
                file = edited.File,
                changes = result.Changes.Select(change => new { path = change.Path, from = change.From, to = change.To }),
                rebake = result.Rebake,
                command = $"tales gen set {generator.Id} --module {module} {string.Join(" ", edits.Select(edit => Quote(edit.ToString())))}",
            });
            return;
        }

        RunProcgen(response, set.Rules!, generator, body, edits, module);
    }

    private void RunProcgen(HttpListenerResponse response, RuleSet rules, Definition generator, JsonObject body, IReadOnlyList<GenEdit> edits, string module)
    {
        ulong seed = body["seed"] is JsonValue seedValue && seedValue.TryGetValue(out ulong given) ? given : 1;
        string instance = Str(body, "instance") is string key && key.Length > 0 ? key : GenRequest.DefaultInstance;
        if (!GeneratedAreas.IsValidInstance(instance))
        {
            WriteJson(response, 400, new { ok = false, error = $"Instance '{instance}' is not a valid key. Use {GeneratedAreas.InstanceFormat}." });
            return;
        }

        Dictionary<string, decimal> parameters = new(StringComparer.Ordinal);
        foreach ((string name, JsonNode? value) in body["params"] as JsonObject ?? [])
        {
            if (value is JsonValue number && number.TryGetValue(out decimal amount))
            {
                parameters[name] = amount;
            }
        }

        string command = $"tales gen run {generator.Id} --module {module} --seed {seed} --instance {instance}"
            + string.Concat(parameters.Select(entry => $" --param {entry.Key}={entry.Value.ToString(CultureInfo.InvariantCulture)}"))
            + string.Concat(edits.Select(edit => $" --set {Quote(edit.ToString())}"))
            + " --trace";
        try
        {
            GenResult result = GeneratorRunner.Run(rules, new GenRequest(generator, seed, instance, parameters, Trace: true), DeterministicRandom.Shared);
            WriteJson(response, 200, new
            {
                ok = true,
                generator = generator.QualifiedId,
                seed,
                instance,
                attempt = result.Attempt + 1,
                parameters = result.Params,
                failures = result.Failures.Select(failure => new { attempt = failure.Attempt + 1, check = failure.Check, message = failure.Message, path = failure.Path }),
                layers = result.Trace.Select(layer => new { id = layer.Id, step = layer.Step, skipped = layer.Skipped, canvas = CanvasJson(layer.Canvas) }),
                command,
            });
        }
        catch (ArgumentException exception)
        {
            WriteJson(response, 200, new { ok = false, error = exception.Message, command });
        }
        catch (RuleFailure failure)
        {
            // No attempt passed its checks: show what the first attempt made
            // without them (as gen run --through <last layer> does), which is
            // what there is to tune.
            object? firstAttempt = null;
            if (failure.Diagnostic.Rule == "gen.require")
            {
                JsonElement layers = generator.Json.GetProperty("layers");
                string last = layers[layers.GetArrayLength() - 1].GetProperty("id").GetString()!;
                try
                {
                    GenResult first = GeneratorRunner.Run(rules, new GenRequest(generator, seed, instance, parameters, Through: last, Trace: true), DeterministicRandom.Shared);
                    firstAttempt = first.Trace.Select(layer => new { id = layer.Id, step = layer.Step, skipped = layer.Skipped, canvas = CanvasJson(layer.Canvas) }).ToList();
                }
                catch (RuleFailure)
                {
                    // A layer fails too; the message already says what went wrong.
                }
            }

            WriteJson(response, 200, new { ok = false, error = failure.Diagnostic.Message, diagnostics = new[] { DiagnosticJson(failure.Diagnostic) }, layers = firstAttempt, command });
        }
    }

    private void WriteProcgenList(HttpListenerResponse response)
    {
        (ModuleSet set, _) = Snapshot();
        RuleSet? rules = set.Rules;
        IEnumerable<Definition> generators = rules?.OfType(DefinitionTypes.Generator).Where(generator => generator.Module == Id) ?? [];
        WriteJson(response, 200, new
        {
            ok = true,
            module = Id,
            generators = generators.OrderBy(generator => generator.Id, StringComparer.Ordinal).Select(generator =>
            {
                JsonElement json = generator.Json;
                JsonElement emit = json.GetProperty("emit");
                return new
                {
                    id = generator.Id,
                    qualifiedId = generator.QualifiedId,
                    name = generator.Name,
                    file = Path.GetRelativePath(_modulePath, generator.File).Replace('\\', '/'),
                    view = emit.GetProperty("view").GetString(),
                    size = new[] { json.GetProperty("size")[0].GetInt32(), json.GetProperty("size")[1].GetInt32() },
                    terrains = GeneratorRunner.Terrains(generator).Select(terrain => new
                    {
                        name = terrain.Name,
                        glyph = terrain.Glyph.ToString(),
                        solid = terrain.Solid,
                        color = TerrainColor(rules!, generator, emit, terrain),
                    }),
                    parameters = GeneratorRunner.Params(generator, null),
                    layers = json.GetProperty("layers").EnumerateArray().Select((layer, index) => new
                    {
                        index,
                        id = layer.GetProperty("id").GetString(),
                        step = layer.GetProperty("step").GetString(),
                        note = layer.TryGetProperty("note", out JsonElement note) ? note.GetString() : null,
                    }),
                    fields = GeneratorEditor.Values(json).Select(field => new { path = field.Path, value = field.Value }),
                    recipes = Recipes(generator.QualifiedId),
                    reviewTarget = $"{DefinitionTypes.Generator.Name}:{generator.QualifiedId}",
                };
            }),
        });
    }

    /// <summary>The bakes recorded in <c>source/gen/</c> for a generator, so the view can open on a baked seed.</summary>
    private List<object> Recipes(string generator)
    {
        List<object> recipes = [];
        string directory = Path.Combine(_modulePath, "source", "gen");
        if (!Directory.Exists(directory))
        {
            return recipes;
        }

        foreach (string file in Directory.GetFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            try
            {
                JsonObject? recipe = JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
                if (recipe?["generator"]?.GetValue<string>() == generator)
                {
                    recipes.Add(new { seed = recipe["seed"]?.GetValue<ulong>(), instance = recipe["instance"]?.GetValue<string>(), parameters = recipe["params"], @out = recipe["out"]?.GetValue<string>() });
                }
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
            {
                // Not a recipe tales gen bake wrote.
            }
        }

        return recipes;
    }

    /// <summary>For overhead output, the colour the tileset gives the glyph a terrain is drawn with; otherwise null.</summary>
    private static string? TerrainColor(RuleSet rules, Definition generator, JsonElement emit, GenTerrain terrain)
    {
        if (rules.TryReference(generator, "$.emit.tileset") is not Definition tileset)
        {
            return null;
        }

        string glyph = emit.TryGetProperty("tiles", out JsonElement tiles) && tiles.TryGetProperty(terrain.Name, out JsonElement mapped)
            ? mapped.GetString()!
            : terrain.Glyph.ToString();
        return tileset.Json.GetProperty("tiles").TryGetProperty(glyph, out JsonElement tile) && tile.TryGetProperty("color", out JsonElement color)
            ? color.GetString()
            : null;
    }

    /// <summary>A canvas for drawing: glyph rows, region numbers, channels from 0 to 1, features, marked edges and locked cells.</summary>
    private static object CanvasJson(GenCanvas canvas)
    {
        int[][] regions = new int[canvas.Height][];
        List<int[]> locked = [];
        for (int y = 0; y < canvas.Height; y++)
        {
            regions[y] = new int[canvas.Width];
            for (int x = 0; x < canvas.Width; x++)
            {
                regions[y][x] = canvas.RegionAt(x, y);
                if (canvas.IsLocked(x, y))
                {
                    locked.Add([x, y]);
                }
            }
        }

        return new
        {
            width = canvas.Width,
            height = canvas.Height,
            rows = canvas.GlyphRows(),
            regions,
            channels = canvas.Channels.ToDictionary(channel => channel, channel => Enumerable.Range(0, canvas.Height)
                .Select(y => Enumerable.Range(0, canvas.Width).Select(x => Math.Round((double)Fixed.ToDecimal(canvas.ChannelAt(channel, x, y)), 3)).ToArray())
                .ToArray()),
            features = canvas.Features.Select(feature => new { kind = feature.Kind, x = feature.X, y = feature.Y }),
            edges = canvas.MarkedEdges().Select(edge => new { a = new[] { edge.A.X, edge.A.Y }, b = new[] { edge.B.X, edge.B.Y }, mark = edge.Edge.ToString().ToLowerInvariant() }),
            locked,
        };
    }

    private static object DiagnosticJson(ModuleDiagnostic diagnostic) => new
    {
        rule = diagnostic.Rule,
        message = diagnostic.Message,
        module = diagnostic.Module,
        file = diagnostic.File,
        path = diagnostic.JsonPath,
    };

    /// <summary>One shell word: single-quoted when it holds anything a shell reads.</summary>
    private static string Quote(string text) =>
        text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or ':' or '=' or ',')
            ? text
            : $"'{text.Replace("'", "'\\''", StringComparison.Ordinal)}'";
}
