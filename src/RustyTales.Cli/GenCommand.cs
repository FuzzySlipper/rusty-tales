using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine.Testing;
using RustyTales.Core;
using RustyTales.Core.Definitions;
using RustyTales.Core.Generation;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;

namespace RustyTales.Cli;

/// <summary><c>tales gen run|bake|sample</c>: run a generator, write what it makes into a module, or survey many seeds.</summary>
internal static class GenCommand
{
    private const string Usage = """
        Usage: tales gen run <generator> --module <path> [--seed <n>] [--instance <key>] [--param <name>=<value>]... [--onto <area file>] [--through <layer>] [--trace] [--modules <dir>]...
               tales gen bake <generator> --module <dir> [--seed <n>] [--instance <key>] [--param <name>=<value>]... [--onto <area file>] [--out <file>] [--force] [--modules <dir>]...
               tales gen sample <generator> --module <dir> [--seeds <a>..<b>] [--instance <key>] [--param <name>=<value>]... [--onto <area file>] [--check] [--modules <dir>]...

        --onto runs the generator onto a hand-made area (a JSON area file, such as
        source/gen/<id>.onto.json): cells that aren't the generator's first terrain
        are locked, layers write only the rest, and the result keeps the area's ID
        and its own fields.
        """;

    private const string RecipeDirectory = "source/gen";

    public static int Run(IReadOnlyList<string> args, Output output, string workingDirectory)
    {
        if (args.Count == 0 || args[0] is not ("run" or "bake" or "sample"))
        {
            return output.UsageError(Usage);
        }

        string verb = args[0];
        (Arguments parsed, string? error) = Arguments.Parse(
            args.Skip(1),
            ["--module", "--modules", "--seed", "--seeds", "--instance", "--param", "--through", "--out", "--onto"],
            ["--trace", "--force", "--check"]);
        if (error is null && (parsed.Positionals.Count != 1 || parsed.Single("--module") is null))
        {
            error = Usage;
        }

        error ??= Misplaced(parsed, verb);
        ulong seed = 1;
        (ulong From, ulong To) seeds = (1, 10);
        Dictionary<string, decimal> parameters = new(StringComparer.Ordinal);
        string instance = parsed.Single("--instance") ?? GenRequest.DefaultInstance;
        error ??= Seed(parsed.Single("--seed"), value => seed = value)
            ?? Seeds(parsed.Single("--seeds"), value => seeds = value)
            ?? Params(parsed.All("--param"), parameters)
            ?? (GeneratedAreas.IsValidInstance(instance) ? null : $"--instance '{instance}' is not a valid key. Use {GeneratedAreas.InstanceFormat}.");
        JsonObject? onto = null;
        string? ontoPath = parsed.Single("--onto") is string ontoGiven ? Path.GetFullPath(ontoGiven, workingDirectory) : null;
        if (error is null && ontoPath is not null)
        {
            (onto, error) = ReadOnto(ontoPath);
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string modulePath = Path.GetFullPath(parsed.Single("--module")!, workingDirectory);
        if (verb != "run" && !Directory.Exists(modulePath))
        {
            return output.UsageError($"tales gen {verb} works on a module directory; {modulePath} isn't one.");
        }

        List<string> searched = parsed.All("--modules").Select(directory => Path.GetFullPath(directory, workingDirectory)).ToList();
        using EngineTestHost host = EngineTestHost.Create();
        return host.Call(engine =>
        {
            CliContainerOpener containers = new(engine.Content);
            ModuleSet set = ModuleLoader.Load(modulePath, searched, containers);
            if (set.Rules is null || !set.IsValid)
            {
                return output.ModuleErrors(set);
            }

            Definition? generator = set.Rules.Find(DefinitionTypes.Generator, parsed.Positionals[0], out string? problem);
            if (generator is null)
            {
                return output.UsageError(problem!);
            }

            try
            {
                Onto? start = null;
                if (onto is not null)
                {
                    try
                    {
                        start = new Onto(onto, GenOnto.Read(generator, JsonDocument.Parse(onto.ToJsonString()).RootElement), ontoPath!);
                    }
                    catch (ArgumentException exception)
                    {
                        return output.UsageError($"--onto {Path.GetRelativePath(workingDirectory, ontoPath!)}: {exception.Message}");
                    }
                }

                return verb switch
                {
                    "run" => RunOnce(set.Rules, generator, new GenRequest(generator, seed, instance, parameters, parsed.Single("--through"), parsed.Has("--trace"), start?.Canvas), start, output),
                    "bake" => Bake(set, generator, new GenRequest(generator, seed, instance, parameters, Onto: start?.Canvas), start, modulePath, parsed, searched, containers, output, workingDirectory),
                    _ => Sample(set, generator, seeds, instance, parameters, start, parsed.Has("--check"), modulePath, searched, containers, output),
                };
            }
            catch (ArgumentException exception)
            {
                return output.UsageError(exception.Message);
            }
            catch (RuleFailure failure)
            {
                return output.Problems([failure.Diagnostic]);
            }
        });
    }

    /// <summary>A hand-made area a run starts from: its JSON, the canvas read from it, and its file.</summary>
    private sealed record Onto(JsonObject Area, GenCanvas Canvas, string File);

    private static (JsonObject? Area, string? Error) ReadOnto(string path)
    {
        if (!File.Exists(path))
        {
            return (null, $"--onto names {path}, which doesn't exist.");
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject area && area["type"]?.GetValue<string>() == "area" && area["id"] is JsonValue)
            {
                return (area, null);
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return (null, $"--onto {path} isn't JSON: {exception.Message}");
        }

        return (null, $"--onto {path} must hold one area definition: {{ \"type\": \"area\", \"id\": ..., \"map\" or \"tilemap\", ... }}.");
    }

    private static JsonObject Emit(Definition generator, GenCanvas canvas, Onto? onto) =>
        onto is null ? GenEmitter.Area(generator, canvas) : GenOnto.Emit(generator, canvas, onto.Area);

    private static int RunOnce(RuleSet rules, Definition generator, GenRequest request, Onto? onto, Output output)
    {
        GenResult result = GeneratorRunner.Run(rules, request, DeterministicRandom.Shared);
        JsonObject? area = request.Through is null ? Emit(generator, result.Canvas, onto) : null;
        if (output.Json)
        {
            output.WriteJson(new
            {
                generator = generator.QualifiedId,
                seed = request.Seed,
                instance = request.Instance,
                attempt = result.Attempt + 1,
                parameters = result.Params,
                through = request.Through,
                canvas = CanvasJson(result.Canvas),
                failures = result.Failures.Select(FailureJson),
                trace = result.Trace.Select(layer => new
                {
                    id = layer.Id,
                    step = layer.Step,
                    skipped = layer.Skipped,
                    canvas = CanvasJson(layer.Canvas),
                }),
                area = area is null ? (JsonElement?)null : JsonDocument.Parse(area.ToJsonString()).RootElement,
            });
            return TalesCli.Ok;
        }

        output.Line($"{generator.QualifiedId}, seed {request.Seed}, instance {request.Instance}: attempt {result.Attempt + 1}{(request.Through is null ? "" : $", through layer {request.Through}")}");
        foreach (GenCheckFailure failure in result.Failures)
        {
            output.Line($"  attempt {failure.Attempt + 1} failed {failure.Check}: {failure.Message}");
        }

        if (result.Params.Count > 0)
        {
            output.Line($"  params: {string.Join(", ", result.Params.Select(entry => $"{entry.Key}={entry.Value.ToString(CultureInfo.InvariantCulture)}"))}");
        }

        // Traced, the last layer's canvas is the result, so it carries the channels.
        for (int index = 0; index < result.Trace.Count; index++)
        {
            GenLayerTrace layer = result.Trace[index];
            output.Line();
            output.Line($"after {layer.Id} ({layer.Step}){(layer.Skipped ? ", skipped: its when didn't hold" : "")}:");
            WriteCanvas(output, layer.Canvas, "  ", channels: index == result.Trace.Count - 1);
        }

        if (result.Trace.Count == 0)
        {
            output.Line();
            output.Line("canvas:");
            WriteCanvas(output, result.Canvas, "  ", channels: true);
        }
        if (area is not null)
        {
            output.Line();
            output.Line("emits:");
            foreach (string line in GenEmitter.FileText(area).TrimEnd().Split('\n'))
            {
                output.Line($"  {line}");
            }
        }

        return TalesCli.Ok;
    }

    private static int Bake(ModuleSet set, Definition generator, GenRequest request, Onto? onto, string modulePath, Arguments parsed, List<string> searched, CliContainerOpener containers, Output output, string workingDirectory)
    {
        GenResult result = GeneratorRunner.Run(set.Rules!, request, DeterministicRandom.Shared);
        JsonObject area = Emit(generator, result.Canvas, onto);
        string areaId = area["id"]!.GetValue<string>();
        string relative = parsed.Single("--out") is string given
            ? Path.GetRelativePath(modulePath, Path.GetFullPath(given, workingDirectory)).Replace('\\', '/')
            : DefaultFile(set, modulePath, areaId);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) || !relative.EndsWith(".json", StringComparison.Ordinal))
        {
            return output.UsageError($"--out must be a .json file inside the module ({modulePath}); '{relative}' isn't.");
        }

        if (relative.StartsWith(ManifestReader.SourceDirectory + "/", StringComparison.Ordinal))
        {
            return output.UsageError($"--out can't be under {ManifestReader.SourceDirectory}/, which is never loaded; bake into the module's definition files, such as areas/{areaId}.json.");
        }

        string target = Path.Combine(modulePath, relative);
        if (onto is not null && Path.GetFullPath(target) == Path.GetFullPath(onto.File))
        {
            return output.UsageError($"--out is the --onto file; keep the hand-made area apart (such as {RecipeDirectory}/{areaId}.onto.json) so it can be baked onto again.");
        }

        string recipePath = Path.Combine(modulePath, RecipeDirectory, $"{areaId}.json");
        if (File.Exists(target) && !RecipeMakes(recipePath, relative) && !parsed.Has("--force"))
        {
            return output.UsageError($"{relative} exists and no recipe in {RecipeDirectory}/ says a bake made it, so it may be hand-written. Pass --force to replace it, or bake to another file with --out.");
        }

        string text = GenEmitter.FileText(area);
        ModuleSet check = ModuleLoader.LoadWith(modulePath, searched, new Dictionary<string, byte[]> { [relative] = System.Text.Encoding.UTF8.GetBytes(text) }, containers);
        if (check.Rules is null || !check.IsValid)
        {
            return output.ModuleErrors(check);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, text);
        Directory.CreateDirectory(Path.GetDirectoryName(recipePath)!);
        JsonObject recipe = new()
        {
            ["generator"] = generator.QualifiedId,
            ["seed"] = request.Seed,
            ["instance"] = request.Instance,
            ["params"] = new JsonObject(result.Params.Select(entry => KeyValuePair.Create(entry.Key, (JsonNode?)JsonValue.Create(entry.Value)))),
            ["out"] = relative,
        };
        string? ontoRelative = onto is null ? null : Path.GetRelativePath(modulePath, onto.File).Replace('\\', '/');
        if (ontoRelative is not null)
        {
            recipe["onto"] = ontoRelative;
        }

        File.WriteAllText(recipePath, recipe.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        string readme = Path.Combine(modulePath, RecipeDirectory, "README.md");
        if (!File.Exists(readme))
        {
            File.WriteAllText(readme, RecipeReadme);
        }

        string command = $"tales gen bake {generator.Id} --module {Path.GetRelativePath(workingDirectory, modulePath)} --seed {request.Seed} --instance {request.Instance}"
            + string.Concat(result.Params.Select(entry => $" --param {entry.Key}={entry.Value.ToString(CultureInfo.InvariantCulture)}"))
            + (onto is null ? "" : $" --onto {Path.GetRelativePath(workingDirectory, onto.File).Replace('\\', '/')}")
            + $" --out {Path.GetRelativePath(workingDirectory, target).Replace('\\', '/')}";
        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                generator = generator.QualifiedId,
                area = areaId,
                file = relative,
                recipe = Path.GetRelativePath(modulePath, recipePath).Replace('\\', '/'),
                attempt = result.Attempt + 1,
                command,
            });
        }
        else
        {
            output.Line($"Baked area {areaId} from {generator.QualifiedId} (seed {request.Seed}, instance {request.Instance}, attempt {result.Attempt + 1}) into {relative}; the module validates with it.");
            output.Line($"Recipe: {Path.GetRelativePath(modulePath, recipePath).Replace('\\', '/')}. To make it again: {command}");
        }

        return TalesCli.Ok;
    }

    private const string RecipeReadme = """
        # Generated areas

        Each JSON file here is the recipe `tales gen bake` wrote for one area file
        of this module: the generator, seed, instance, parameters and output file,
        and with "onto" the hand-made area it ran onto (kept here too). Nothing in
        this folder is loaded.

        To make an area again, run the command `tales gen bake` printed, or build
        it from the recipe:

            tales gen bake <generator> --module <this module> --seed <seed> --instance <instance> --param <name>=<value>... [--onto <this module>/<onto>] --out <this module>/<out>

        Change the generator (or its fragments) rather than the area file, then
        bake again. `tales gen run` with the same options shows the canvas and
        `--trace` shows it after each layer.
        """;

    private static int Sample(ModuleSet set, Definition generator, (ulong From, ulong To) seeds, string instance, Dictionary<string, decimal> parameters, Onto? onto, bool check, string modulePath, List<string> searched, CliContainerOpener containers, Output output)
    {
        List<SampleRun> runs = [];
        string? checkFile = null;
        for (ulong seed = seeds.From; seed <= seeds.To; seed++)
        {
            GenRequest request = new(generator, seed, instance, parameters, Onto: onto?.Canvas);
            try
            {
                GenResult result = GeneratorRunner.Run(set.Rules!, request, DeterministicRandom.Shared);
                JsonObject area = Emit(generator, result.Canvas, onto);
                List<ModuleDiagnostic> problems = [];
                if (check)
                {
                    checkFile ??= DefaultFile(set, modulePath, area["id"]!.GetValue<string>());
                    ModuleSet loaded = ModuleLoader.LoadWith(modulePath, searched, new Dictionary<string, byte[]> { [checkFile] = System.Text.Encoding.UTF8.GetBytes(GenEmitter.FileText(area)) }, containers);
                    problems.AddRange(loaded.Diagnostics);
                }

                runs.Add(new SampleRun(seed, result, Reach(generator, result.Canvas), problems, null));
            }
            catch (RuleFailure failure)
            {
                runs.Add(new SampleRun(seed, null, [], [], failure.Diagnostic));
            }

            if (seed == ulong.MaxValue)
            {
                break;
            }
        }

        List<SampleRun> made = runs.Where(run => run.Result is not null).ToList();
        List<string> kinds = made.SelectMany(run => run.Result!.Canvas.Features.Select(feature => feature.Kind)).Distinct().Order(StringComparer.Ordinal).ToList();
        bool ok = made.Count == runs.Count && runs.All(run => run.Problems.Count == 0);
        if (output.Json)
        {
            output.WriteJson(new
            {
                ok,
                generator = generator.QualifiedId,
                instance,
                parameters = GeneratorRunner.Params(generator, parameters),
                checkedAreas = check,
                runs = runs.Select(run => new
                {
                    seed = run.Seed,
                    attempt = run.Result is null ? (int?)null : run.Result.Attempt + 1,
                    failed = run.Failure is null ? null : output.ToJson(run.Failure),
                    regions = run.Result?.Canvas.RegionCount(),
                    features = run.Result is null ? null : kinds.ToDictionary(kind => kind, kind => run.Result.Canvas.CountFeatures(kind)),
                    reach = run.Reach,
                    problems = run.Problems.Select(output.ToJson),
                }),
            });
            return ok ? TalesCli.Ok : TalesCli.Invalid;
        }

        output.Line($"{generator.QualifiedId}, instance {instance}, seeds {seeds.From}..{seeds.To}: {made.Count} of {runs.Count} made{(check ? $", {made.Count(run => run.Problems.Count == 0)} emitted areas validate" : "")}");
        if (made.Count > 0)
        {
            output.Line($"  attempts: {Spread(made.Select(run => (decimal)run.Result!.Attempt + 1))}");
            output.Line($"  regions: {Spread(made.Select(run => (decimal)run.Result!.Canvas.RegionCount()))}");
            foreach (string kind in kinds)
            {
                output.Line($"  {kind}: {Spread(made.Select(run => (decimal)run.Result!.Canvas.CountFeatures(kind)))}");
            }

            foreach (string label in made.SelectMany(run => run.Reach.Keys).Distinct())
            {
                output.Line($"  steps {label}: {Spread(made.Where(run => run.Reach.ContainsKey(label)).Select(run => (decimal)run.Reach[label]))}");
            }
        }

        foreach (SampleRun run in runs.Where(run => run.Failure is not null))
        {
            output.Line($"  seed {run.Seed} failed: {run.Failure!.Message}");
        }

        foreach (SampleRun run in runs.Where(run => run.Problems.Count > 0))
        {
            output.Line($"  seed {run.Seed} emits an area that doesn't validate:");
            foreach (ModuleDiagnostic problem in run.Problems)
            {
                output.Line($"    {problem.Rule}: {problem.Message} ({problem.JsonPath})");
            }
        }

        return ok ? TalesCli.Ok : TalesCli.Invalid;
    }

    private sealed record SampleRun(ulong Seed, GenResult? Result, Dictionary<string, int> Reach, List<ModuleDiagnostic> Problems, ModuleDiagnostic? Failure);

    /// <summary>For each <c>connected</c> check, the longest walk from its first feature to the others.</summary>
    private static Dictionary<string, int> Reach(Definition generator, GenCanvas canvas)
    {
        Dictionary<string, int> reach = [];
        if (!generator.Json.TryGetProperty("require", out JsonElement checks))
        {
            return reach;
        }

        foreach (JsonElement check in checks.EnumerateArray())
        {
            if (!check.TryGetProperty("connected", out JsonElement connected) || connected.GetArrayLength() < 1)
            {
                continue;
            }

            List<string> kinds = connected.EnumerateArray().Select(kind => kind.GetString()!).ToList();
            string first = kinds[0];
            List<GenFeature> others = canvas.Features.Where(feature => kinds.Contains(feature.Kind) && feature.Kind != first).ToList();
            if (others.Count == 0 || canvas.CountFeatures(first) == 0)
            {
                continue;
            }

            reach[$"{first} to {string.Join("/", kinds.Skip(1))}"] = others.Max(feature => canvas.DistanceTo(first, feature.X, feature.Y));
        }

        return reach;
    }

    private static string Spread(IEnumerable<decimal> values)
    {
        List<decimal> all = values.ToList();
        string mean = all.Average().ToString("0.#", CultureInfo.InvariantCulture);
        return string.Create(CultureInfo.InvariantCulture, $"min {all.Min()}, mean {mean}, max {all.Max()}");
    }

    /// <summary>Where an area is baked without --out: the file that already defines it in this module, or areas/&lt;id&gt;.json.</summary>
    private static string DefaultFile(ModuleSet set, string modulePath, string areaId)
    {
        Definition? existing = set.Rules!.OfType(DefinitionTypes.Area).FirstOrDefault(area => area.Id == areaId && area.Module == set.Root!.Id);
        return existing is null
            ? $"areas/{areaId}.json"
            : Path.GetRelativePath(modulePath, existing.File).Replace('\\', '/');
    }

    private static bool RecipeMakes(string recipePath, string relative)
    {
        if (!File.Exists(recipePath))
        {
            return false;
        }

        try
        {
            using JsonDocument recipe = JsonDocument.Parse(File.ReadAllText(recipePath));
            return recipe.RootElement.TryGetProperty("out", out JsonElement file) && file.GetString() == relative;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static object CanvasJson(GenCanvas canvas) => new
    {
        width = canvas.Width,
        height = canvas.Height,
        rows = canvas.GlyphRows(),
        legend = canvas.Terrains.ToDictionary(terrain => terrain.Glyph.ToString(), terrain => terrain.Name),
        regions = canvas.RegionCount(),
        features = canvas.Features.Select(feature => new { kind = feature.Kind, at = new[] { feature.X, feature.Y } }),
        channels = canvas.Channels.ToDictionary(channel => channel, canvas.ChannelRows),
    };

    private static object FailureJson(GenCheckFailure failure) => new { attempt = failure.Attempt + 1, check = failure.Check, message = failure.Message };

    private static void WriteCanvas(Output output, GenCanvas canvas, string indent, bool channels)
    {
        foreach (string row in canvas.GlyphRows())
        {
            output.Line($"{indent}{row}");
        }

        output.Line($"{indent}terrain: {string.Join(", ", canvas.Terrains.Select(terrain => $"{terrain.Glyph} {terrain.Name}{(terrain.Solid ? " (solid)" : "")}"))}; {canvas.RegionCount()} region{(canvas.RegionCount() == 1 ? "" : "s")}");
        if (canvas.Features.Count > 0)
        {
            output.Line($"{indent}features: {string.Join(", ", canvas.Features.Select(feature => $"{feature.Kind} [{feature.X}, {feature.Y}]"))}");
        }

        if (!channels)
        {
            return;
        }

        foreach (string channel in canvas.Channels)
        {
            output.Line($"{indent}channel {channel} (tenths, 0-9):");
            foreach (string row in canvas.ChannelRows(channel))
            {
                output.Line($"{indent}  {row}");
            }
        }
    }

    private static string? Misplaced(Arguments parsed, string verb)
    {
        (string Option, string[] Verbs)[] only =
        [
            ("--seed", ["run", "bake"]),
            ("--seeds", ["sample"]),
            ("--through", ["run"]),
            ("--trace", ["run"]),
            ("--out", ["bake"]),
            ("--force", ["bake"]),
            ("--check", ["sample"]),
        ];
        foreach ((string option, string[] verbs) in only)
        {
            if ((parsed.Single(option) is not null || parsed.Has(option)) && !verbs.Contains(verb))
            {
                return $"{option} is for tales gen {string.Join(" and ", verbs)}, not {verb}.";
            }
        }

        return null;
    }

    private static string? Seed(string? text, Action<ulong> set)
    {
        if (text is null)
        {
            return null;
        }

        if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong value))
        {
            return $"--seed must be a whole number, but was '{text}'.";
        }

        set(value);
        return null;
    }

    private static string? Seeds(string? text, Action<(ulong, ulong)> set)
    {
        if (text is null)
        {
            return null;
        }

        string[] parts = text.Split("..");
        if (parts.Length != 2
            || !ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out ulong from)
            || !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out ulong to)
            || to < from)
        {
            return $"--seeds is a range of whole numbers such as 1..20, but was '{text}'.";
        }

        set((from, to));
        return null;
    }

    private static string? Params(IReadOnlyList<string> given, Dictionary<string, decimal> parameters)
    {
        foreach (string entry in given)
        {
            int equals = entry.IndexOf('=');
            if (equals <= 0 || !decimal.TryParse(entry[(equals + 1)..], NumberStyles.Number, CultureInfo.InvariantCulture, out decimal value))
            {
                return $"--param is <name>=<number>, such as depth=3, but was '{entry}'.";
            }

            parameters[entry[..equals]] = value;
        }

        return null;
    }
}
