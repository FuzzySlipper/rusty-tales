using System.Globalization;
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
using RustyTales.Sdk;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales gen run|bake|sample|set</c>: run a generator, write what it makes
/// into a module, survey many seeds, or change numbers in the generator.
/// </summary>
internal static class GenCommand
{
    public const string Usage = """
        Usage: tales gen run <generator> --module <path> [--seed <n>] [--instance <key>] [--param <name>=<value>]... [--set <path>=<value>]... [--onto <area file>] [--through <layer>] [--trace] [--modules <dir>]...
               tales gen bake <generator> --module <dir> [--seed <n>] [--instance <key>] [--param <name>=<value>]... [--onto <area file>] [--out <file>] [--force] [--modules <dir>]...
               tales gen sample <generator> --module <dir> [--seeds <a>..<b>] [--instance <key>] [--param <name>=<value>]... [--set <path>=<value>]... [--onto <area file>] [--check] [--modules <dir>]...
               tales gen set <generator> --module <dir> <path>=<value>... [--modules <dir>]...

        --onto runs the generator onto a hand-made area (a JSON area file, such as
        source/gen/<id>.onto.json): cells that aren't the generator's first terrain
        are locked, layers write only the rest, and the result keeps the area's ID
        and its own fields.

        --set tries a change without writing it; tales gen set writes it into the
        generator's file, changing only that value's text, once the module
        validates with it. A path starts at the generator as diagnostics print
        it ($.layers[2].fill, $.params.depth, $.layers[0].noise.base.scale); a
        value that isn't JSON is text, such as an expression.
        """;

    private const string RecipeDirectory = "source/gen";

    public static int Run(IReadOnlyList<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        if (args.Count == 0 || args[0] is not ("run" or "bake" or "sample" or "set"))
        {
            return output.UsageError(Usage);
        }

        string verb = args[0];
        (Arguments parsed, string? error) = Arguments.Parse(
            args.Skip(1),
            ["--module", "--modules", "--seed", "--seeds", "--instance", "--param", "--through", "--out", "--onto", "--set"],
            ["--trace", "--force", "--check"]);
        bool positionalsFit = verb == "set" ? parsed.Positionals.Count >= 2 : parsed.Positionals.Count == 1;
        if (error is null && (!positionalsFit || parsed.Single("--module") is null))
        {
            error = verb == "set" && parsed.Positionals.Count == 1
                ? $"{Usage}\nName at least one change, such as $.layers[0].fill=0.5."
                : Usage;
        }

        error ??= Misplaced(parsed, verb);
        List<GenEdit> edits = [];
        if (error is null)
        {
            try
            {
                IEnumerable<string> changes = verb == "set" ? parsed.Positionals.Skip(1) : parsed.All("--set");
                edits = changes.Select(GenEdit.Parse).ToList();
            }
            catch (ArgumentException exception)
            {
                error = exception.Message;
            }
        }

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
        if ((verb != "run" || edits.Count > 0) && !Directory.Exists(modulePath))
        {
            return output.UsageError($"tales gen {verb}{(edits.Count > 0 && verb == "run" ? " --set" : "")} works on a module directory; {modulePath} isn't one.");
        }

        List<string> searched = parsed.All("--modules").Select(directory => Path.GetFullPath(directory, workingDirectory)).ToList();
        using EngineTestHost host = EngineTestHost.Create();
        return host.Call(engine =>
        {
            EngineContainerOpener containers = new(engine.Content);
            ModuleSet set = ModuleLoader.Load(modulePath, searched, containers, domains: domains);
            if (set.Rules is null || !set.IsValid)
            {
                return output.ModuleErrors(set);
            }

            Definition? generator = set.Rules.Find(DefinitionTypes.Generator, parsed.Positionals[0], out string? problem);
            if (generator is null)
            {
                return output.UsageError(problem!);
            }

            Edited? edited = null;
            if (edits.Count > 0)
            {
                ModuleSet check;
                try
                {
                    (check, edited) = Edit(set, generator, edits, modulePath, searched, containers);
                }
                catch (ArgumentException exception)
                {
                    return output.UsageError(exception.Message);
                }

                if (check.Rules is null || !check.IsValid)
                {
                    return output.ModuleErrors(check);
                }

                set = check;
                generator = check.Rules.Find(DefinitionTypes.Generator, generator.QualifiedId, out _)!;
            }

            if (verb == "set")
            {
                return Write(edited!, Written(set, edited!, edits, modulePath, workingDirectory), output);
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
                    "run" => RunOnce(set.Rules!, generator, new GenRequest(generator, seed, instance, parameters, parsed.Single("--through"), parsed.Has("--trace"), start?.Canvas), start, edits, output),
                    "bake" => Bake(set, generator, new GenRequest(generator, seed, instance, parameters, Onto: start?.Canvas), start, modulePath, parsed, searched, containers, output, workingDirectory),
                    _ => Sample(set, generator, seeds, instance, parameters, start, edited, parsed.Has("--check"), modulePath, searched, containers, output),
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

    /// <summary>A generator as it was before changes, its file (module-relative) and the file's text with them.</summary>
    internal sealed record Edited(Definition Before, string File, string Text);

    /// <summary>One value <c>tales gen set</c> wrote: its path and its JSON before (null when it was added) and after.</summary>
    internal sealed record Change(string Path, string? From, string? To);

    /// <summary>What <c>tales gen set</c> wrote, and the bake commands of the areas made from the generator.</summary>
    internal sealed record SetResult(IReadOnlyList<Change> Changes, IReadOnlyList<string> Rebake);

    /// <summary>
    /// The module set loaded with <paramref name="edits"/> made to the
    /// generator's file in memory (check it is valid before using it), and the
    /// edited file. The generator must be in the module at <paramref name="modulePath"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The generator is in another module, or an edit's path names nothing; the message names the file.</exception>
    internal static (ModuleSet Set, Edited Edited) Edit(ModuleSet set, Definition generator, IReadOnlyList<GenEdit> edits, string modulePath, IReadOnlyList<string> searched, IModuleContainerOpener? containers)
    {
        if (generator.Module != set.Root!.Id)
        {
            throw new ArgumentException($"{generator.QualifiedId} is in module {generator.Module}; open that module to change it.");
        }

        string file = Path.GetRelativePath(modulePath, generator.File).Replace('\\', '/');
        string text;
        try
        {
            text = GeneratorEditor.Apply(File.ReadAllText(generator.File), generator.Id, edits);
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException($"{file}: {exception.Message}", exception);
        }

        ModuleSet check = ModuleLoader.LoadWith(modulePath, searched, new Dictionary<string, byte[]> { [file] = System.Text.Encoding.UTF8.GetBytes(text) }, containers, set.Rules!.Domains);
        return (check, new Edited(generator, file, text));
    }

    /// <summary>Writes checked changes into the generator's file; <paramref name="set"/> is the set loaded with them.</summary>
    internal static SetResult Written(ModuleSet set, Edited edited, IReadOnlyList<GenEdit> edits, string modulePath, string workingDirectory)
    {
        File.WriteAllText(Path.Combine(modulePath, edited.File), edited.Text);
        Definition after = set.Rules!.Find(DefinitionTypes.Generator, edited.Before.QualifiedId, out _)!;
        List<Change> changes = edits
            .Select(edit => new Change(edit.Path, GeneratorEditor.Read(edited.Before.Json, edit.Path)?.GetRawText(), GeneratorEditor.Read(after.Json, edit.Path)?.GetRawText()))
            .ToList();
        return new SetResult(changes, Rebakes(modulePath, edited.Before.QualifiedId, workingDirectory));
    }

    /// <summary><c>tales gen set</c>'s report: what changed and which baked areas came from the generator.</summary>
    private static int Write(Edited edited, SetResult result, Output output)
    {
        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                generator = edited.Before.QualifiedId,
                file = edited.File,
                changes = result.Changes.Select(change => new { path = change.Path, from = change.From, to = change.To }),
                rebake = result.Rebake,
            });
            return TalesCli.Ok;
        }

        foreach (Change change in result.Changes)
        {
            output.Line($"Set {change.Path} {(change.From is null ? "" : $"from {change.From} ")}to {change.To} in {edited.File}.");
        }

        output.Line($"The module validates with {edited.Before.QualifiedId} changed.");
        if (result.Rebake.Count > 0)
        {
            output.Line($"Areas baked from it keep the old result until baked again:");
            foreach (string command in result.Rebake)
            {
                output.Line($"  {command}");
            }
        }

        return TalesCli.Ok;
    }

    /// <summary>The <c>tales gen bake</c> command of each recipe in <c>source/gen/</c> made from <paramref name="generator"/>.</summary>
    internal static List<string> Rebakes(string modulePath, string generator, string workingDirectory)
    {
        List<string> commands = [];
        string directory = Path.Combine(modulePath, RecipeDirectory);
        if (!Directory.Exists(directory))
        {
            return commands;
        }

        string module = Path.GetRelativePath(workingDirectory, modulePath).Replace('\\', '/');
        foreach (string recipePath in Directory.GetFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            try
            {
                using JsonDocument recipe = JsonDocument.Parse(File.ReadAllText(recipePath));
                JsonElement root = recipe.RootElement;
                if (!root.TryGetProperty("generator", out JsonElement made) || made.GetString() != generator)
                {
                    continue;
                }

                string command = $"tales gen bake {generator[(generator.IndexOf(':') + 1)..]} --module {module} --seed {root.GetProperty("seed").GetRawText()} --instance {root.GetProperty("instance").GetString()}";
                if (root.TryGetProperty("params", out JsonElement given))
                {
                    command += string.Concat(given.EnumerateObject().Select(entry => $" --param {entry.Name}={entry.Value.GetRawText()}"));
                }

                if (root.TryGetProperty("onto", out JsonElement onto))
                {
                    command += $" --onto {module}/{onto.GetString()}";
                }

                commands.Add($"{command} --out {module}/{root.GetProperty("out").GetString()}");
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // Not a recipe this command wrote; it isn't one to bake again.
            }
        }

        return commands;
    }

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

    private static JsonObject Emit(Definition generator, GenCanvas canvas, Onto? onto, RuleSet rules) =>
        onto is null ? GenEmitter.Area(generator, canvas, rules: rules) : GenOnto.Emit(generator, canvas, onto.Area, rules);

    private static int RunOnce(RuleSet rules, Definition generator, GenRequest request, Onto? onto, IReadOnlyList<GenEdit> edits, Output output)
    {
        GenResult result = GeneratorRunner.Run(rules, request, DeterministicRandom.Shared);
        JsonObject? area = request.Through is null ? Emit(generator, result.Canvas, onto, rules) : null;
        JsonObject? tactics = area is null ? null : GenEmitter.Tactics(generator, result.Canvas, area["id"]?.GetValue<string>());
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
                changes = edits.Select(edit => edit.ToString()),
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
                tactics = tactics is null ? (JsonElement?)null : JsonDocument.Parse(tactics.ToJsonString()).RootElement,
            });
            return TalesCli.Ok;
        }

        output.Line($"{generator.QualifiedId}, seed {request.Seed}, instance {request.Instance}: attempt {result.Attempt + 1}{(request.Through is null ? "" : $", through layer {request.Through}")}");
        if (edits.Count > 0)
        {
            output.Line($"  with changes not written: {string.Join(", ", edits)}");
        }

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

        if (tactics is not null)
        {
            output.Line();
            output.Line("emits tactics:");
            foreach (string line in GenEmitter.FileText(tactics).TrimEnd().Split('\n'))
            {
                output.Line($"  {line}");
            }
        }

        return TalesCli.Ok;
    }

    private static int Bake(ModuleSet set, Definition generator, GenRequest request, Onto? onto, string modulePath, Arguments parsed, List<string> searched, EngineContainerOpener containers, Output output, string workingDirectory)
    {
        GenResult result = GeneratorRunner.Run(set.Rules!, request, DeterministicRandom.Shared);
        JsonObject area = Emit(generator, result.Canvas, onto, set.Rules!);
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

        JsonObject? tactics = GenEmitter.Tactics(generator, result.Canvas, areaId);
        string text = GenEmitter.FileText(tactics is null ? (JsonNode)area : new JsonArray(area, tactics));
        ModuleSet check = ModuleLoader.LoadWith(modulePath, searched, new Dictionary<string, byte[]> { [relative] = System.Text.Encoding.UTF8.GetBytes(text) }, containers, set.Rules!.Domains);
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

    private static int Sample(ModuleSet set, Definition generator, (ulong From, ulong To) seeds, string instance, Dictionary<string, decimal> parameters, Onto? onto, Edited? edited, bool check, string modulePath, List<string> searched, EngineContainerOpener containers, Output output)
    {
        List<SampleRun> runs = [];
        string? checkFile = null;
        for (ulong seed = seeds.From; seed <= seeds.To; seed++)
        {
            GenRequest request = new(generator, seed, instance, parameters, Onto: onto?.Canvas);
            try
            {
                GenResult result = GeneratorRunner.Run(set.Rules!, request, DeterministicRandom.Shared);
                JsonObject area = Emit(generator, result.Canvas, onto, set.Rules!);
                List<ModuleDiagnostic> problems = [];
                if (check)
                {
                    checkFile ??= DefaultFile(set, modulePath, area["id"]!.GetValue<string>());
                    Dictionary<string, byte[]> files = new() { [checkFile] = System.Text.Encoding.UTF8.GetBytes(GenEmitter.FileText(area)) };
                    if (edited is not null)
                    {
                        files[edited.File] = System.Text.Encoding.UTF8.GetBytes(edited.Text);
                    }

                    ModuleSet loaded = ModuleLoader.LoadWith(modulePath, searched, files, containers, set.Rules!.Domains);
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
                    budgets = run.Result is null || run.Result.Canvas.LayerBudgets.Count == 0 ? null : run.Result.Canvas.LayerBudgets,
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
        budgets = canvas.LayerBudgets.Count == 0 ? null : canvas.LayerBudgets,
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
            ("--instance", ["run", "bake", "sample"]),
            ("--param", ["run", "bake", "sample"]),
            ("--onto", ["run", "bake", "sample"]),
            ("--set", ["run", "sample"]),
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
