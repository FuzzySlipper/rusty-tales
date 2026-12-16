using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Generation;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Generation;

/// <summary>
/// One run of a generator. <paramref name="Instance"/> names what is being
/// made (a bake, "floor_3"); with the seed it decides every draw.
/// <paramref name="Through"/> stops after that layer, without the required
/// checks, to look at a run part way. <paramref name="Onto"/> is a canvas
/// read from hand-made content (<see cref="GenOnto"/>) to start from in place
/// of a blank one.
/// </summary>
public sealed record GenRequest(
    Definition Generator,
    ulong Seed,
    string Instance = GenRequest.DefaultInstance,
    IReadOnlyDictionary<string, decimal>? Params = null,
    string? Through = null,
    bool Trace = false,
    GenCanvas? Onto = null)
{
    public const string DefaultInstance = "main";
}

/// <summary>The canvas after one layer, when a run is traced.</summary>
public sealed record GenLayerTrace(string Id, string Step, bool Skipped, GenCanvas Canvas);

/// <summary>
/// A required check, or a layer that couldn't finish (a <c>wfc</c> layer out
/// of tries), that failed one attempt; <paramref name="Path"/> is where in the
/// generator.
/// </summary>
public sealed record GenCheckFailure(int Attempt, string Check, string Message, string Path);

/// <summary>A finished run: the canvas, the attempt (from 0) that passed, and what failed before it.</summary>
public sealed record GenResult(
    GenCanvas Canvas,
    int Attempt,
    IReadOnlyDictionary<string, decimal> Params,
    IReadOnlyList<GenLayerTrace> Trace,
    IReadOnlyList<GenCheckFailure> Failures);

/// <summary>
/// Runs a generator: the layers in order on a fresh canvas, then its required
/// checks, attempt after attempt until one passes. A layer that can't finish
/// (a <c>wfc</c> layer out of tries) fails its attempt as a check would.
/// Every draw is scoped
/// <c>tales.gen.&lt;generator&gt;.&lt;instance&gt;.&lt;attempt&gt;.&lt;layer id&gt;</c>.
/// </summary>
/// <exception cref="RuleFailure">A rule failed while running, or every attempt failed a check; it names the generator and path.</exception>
public static class GeneratorRunner
{
    public static GenResult Run(RuleSet rules, GenRequest request, ITalesRandom random)
    {
        Definition generator = request.Generator;
        Dictionary<string, decimal> parameters = Params(generator, request.Params);
        int attempts = generator.Json.TryGetProperty("attempts", out JsonElement declared) ? declared.GetInt32() : 1;
        List<GenCheckFailure> failures = [];
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            GenRandom attemptRandom = new(random, request.Seed, $"tales.gen.{generator.QualifiedId}.{request.Instance}.{attempt}");
            GenCanvas canvas = request.Onto?.Copy() ?? NewCanvas(generator);
            canvas.RegionWalls = IsFirstPerson(generator);
            JsonElement? emitDoors = generator.Json.GetProperty("emit").TryGetProperty("doors", out JsonElement defaultDoors) ? defaultDoors : null;
            GenScope scope = new(
                canvas,
                parameters,
                attempt,
                countLockedDoors: () => CountLockedDoors(canvas, emitDoors),
                isLockedDoor: (a, b) => IsLockedDoor(emitDoors, canvas, a, b));
            List<GenLayerTrace> trace = [];
            JsonElement layers = generator.Json.GetProperty("layers");
            bool stopped = false;
            GenCheckFailure? unfinished = null;
            for (int index = 0; index < layers.GetArrayLength(); index++)
            {
                JsonElement layer = layers[index];
                string id = layer.GetProperty("id").GetString()!;
                string step = layer.GetProperty("step").GetString()!;
                LayerRun run = new(rules, generator, $"$.layers[{index}]", layer, canvas, attemptRandom.Child(id), scope);
                bool skipped = run.Has("when") && !run.Value("when").Boolean;
                if (!skipped)
                {
                    IGeneratorStep registered = rules.Domains.FindStep(step)
                        ?? throw new ArgumentException($"'{step}' is not a generator step.");
                    registered.Run(run);
                }

                if (run.Failure is string failure)
                {
                    unfinished = new GenCheckFailure(attempt, $"layer '{id}'", failure, $"$.layers[{index}]");
                    break;
                }

                if (request.Trace)
                {
                    trace.Add(new GenLayerTrace(id, step, skipped, canvas.Copy()));
                }

                if (request.Through == id)
                {
                    stopped = true;
                    break;
                }
            }

            if (unfinished is not null)
            {
                failures.Add(unfinished);
                continue;
            }

            if (request.Through is not null && !stopped)
            {
                throw new ArgumentException($"'{request.Through}' is not a layer of {generator.QualifiedId}. Layers: {string.Join(", ", layers.EnumerateArray().Select(layer => layer.GetProperty("id").GetString()))}.");
            }

            List<GenCheckFailure> failed = stopped ? [] : Check(rules, generator, canvas, scope, attempt);
            if (failed.Count == 0)
            {
                return new GenResult(canvas, attempt, parameters, trace, failures);
            }

            failures.AddRange(failed);
        }

        GenCheckFailure last = failures[^1];
        string summary = string.Join("; ", failures.GroupBy(failure => failure.Check).Select(group => $"{group.Key} failed {group.Count()} time{(group.Count() == 1 ? "" : "s")}"));
        bool layerFailed = last.Path != "$.require";
        (string module, string file, string path) = generator.DiagnosticLocation(last.Path);
        string ending = layerFailed
            ? "Raise \"attempts\" or change the layer."
            : "Raise \"attempts\", loosen the check, or change the layers it depends on.";
        throw new RuleFailure(new ModuleDiagnostic(
            layerFailed ? "gen.layer" : "gen.require",
            $"{generator.QualifiedId} made nothing that passed its {(layerFailed ? "layers and checks" : "checks")} with seed {request.Seed}, instance '{request.Instance}', in {attempts} attempt{(attempts == 1 ? "" : "s")} ({summary}). Last: {last.Message} {ending}",
            module,
            file,
            path));
    }

    /// <summary>The run's parameters: the generator's defaults, then the ones given.</summary>
    public static Dictionary<string, decimal> Params(Definition generator, IReadOnlyDictionary<string, decimal>? given)
    {
        Dictionary<string, decimal> parameters = new(StringComparer.Ordinal);
        if (generator.Json.TryGetProperty("params", out JsonElement declared))
        {
            foreach (JsonProperty entry in declared.EnumerateObject())
            {
                parameters[entry.Name] = entry.Value.GetDecimal();
            }
        }

        foreach ((string name, decimal value) in given ?? new Dictionary<string, decimal>())
        {
            if (!parameters.ContainsKey(name))
            {
                string known = parameters.Count == 0 ? "It declares none." : $"It declares: {string.Join(", ", parameters.Keys.Order(StringComparer.Ordinal))}.";
                throw new ArgumentException($"'{name}' is not a parameter of {generator.QualifiedId}. {known}");
            }

            parameters[name] = value;
        }

        return parameters;
    }

    /// <summary>A generator's terrains in declaration order; the canvas starts as the first.</summary>
    public static List<GenTerrain> Terrains(Definition generator)
    {
        List<GenTerrain> terrains = [];
        foreach (JsonProperty entry in generator.Json.GetProperty("terrain").EnumerateObject())
        {
            bool solid = entry.Value.TryGetProperty("solid", out JsonElement flag) && flag.GetBoolean();
            terrains.Add(new GenTerrain(entry.Name, entry.Value.GetProperty("glyph").GetString()![0], solid, terrains.Count));
        }

        return terrains;
    }

    private static GenCanvas NewCanvas(Definition generator)
    {
        JsonElement size = generator.Json.GetProperty("size");
        return new GenCanvas(size[0].GetInt32(), size[1].GetInt32(), Terrains(generator));
    }

    private static bool IsFirstPerson(Definition generator) =>
        generator.Json.TryGetProperty("emit", out JsonElement emit)
        && emit.TryGetProperty("view", out JsonElement view)
        && view.GetString() == "first_person";

    private static List<GenCheckFailure> Check(RuleSet rules, Definition generator, GenCanvas canvas, GenScope scope, int attempt)
    {
        List<GenCheckFailure> failures = [];
        if (!generator.Json.TryGetProperty("require", out JsonElement checks))
        {
            return failures;
        }

        JsonElement? emitDoors = generator.Json.GetProperty("emit").TryGetProperty("doors", out JsonElement defaultDoors) ? defaultDoors : null;
        for (int index = 0; index < checks.GetArrayLength(); index++)
        {
            JsonElement check = checks[index];
            string path = $"$.require[{index}]";
            string? message = check.TryGetProperty("message", out JsonElement text) ? text.GetString() : null;
            if (check.TryGetProperty("connected", out JsonElement connected))
            {
                List<string> kinds = connected.EnumerateArray().Select(kind => kind.GetString()!).ToList();
                bool avoidLockedDoors = check.TryGetProperty("avoid_locked_doors", out JsonElement avoidEl) && avoidEl.GetBoolean();
                bool throughLockedDoor = check.TryGetProperty("through_locked_door", out JsonElement throughLockedEl) && throughLockedEl.GetBoolean();
                bool throughDoors = !check.TryGetProperty("through_doors", out JsonElement throughEl) || throughEl.GetBoolean();
                string label = $"connected [{string.Join(", ", kinds)}]";
                string? problem = throughLockedDoor
                    ? SeparatedByLockedDoor(canvas, kinds, emitDoors)
                    : Connected(canvas, kinds, emitDoors, avoidLockedDoors, throughDoors);
                if (problem is not null)
                {
                    failures.Add(new GenCheckFailure(attempt, label, message is null ? problem : $"{message} ({problem})", "$.require"));
                }
            }

            if (check.TryGetProperty("separated_by_locked_door", out JsonElement separated))
            {
                List<string> kinds = separated.EnumerateArray().Select(kind => kind.GetString()!).ToList();
                string label = $"separated_by_locked_door [{string.Join(", ", kinds)}]";
                if (SeparatedByLockedDoor(canvas, kinds, emitDoors) is string problem)
                {
                    failures.Add(new GenCheckFailure(attempt, label, message is null ? problem : $"{message} ({problem})", "$.require"));
                }
            }

            if (check.TryGetProperty("key_group", out JsonElement keyGroupEl))
            {
                string keyKind = keyGroupEl.GetString()!;
                int requiredCount = check.TryGetProperty("count", out JsonElement countEl) ? Math.Max(1, countEl.GetInt32()) : 1;
                string fromKind = check.TryGetProperty("from", out JsonElement fromEl) ? fromEl.GetString()! : "entry";
                string? toKind = check.TryGetProperty("to", out JsonElement toEl) ? toEl.GetString() : null;
                bool behindLock = !check.TryGetProperty("behind_lock", out JsonElement blEl) || blEl.GetBoolean();
                int spreadRegions = check.TryGetProperty("spread_regions", out JsonElement srEl) ? Math.Max(1, srEl.GetInt32()) : 0;
                string label = $"key_group '{keyKind}' (count {requiredCount})";
                if (CheckKeyGroup(canvas, emitDoors, keyKind, requiredCount, fromKind, toKind, behindLock, spreadRegions) is string problem)
                {
                    failures.Add(new GenCheckFailure(attempt, label, message is null ? problem : $"{message} ({problem})", "$.require"));
                }
            }

            if (check.TryGetProperty("holds", out _))
            {
                CompiledExpression holds = rules.Expression(generator, $"{path}.holds");
                scope.Cell = null;
                bool passed = LayerRun.Located(generator, $"{path}.holds", () => new Evaluator(rules, null).Evaluate(holds, new Scope(null, null, Gen: scope)).Boolean);
                if (!passed)
                {
                    failures.Add(new GenCheckFailure(attempt, $"holds '{holds.Text}'", message ?? $"'{holds.Text}' does not hold.", "$.require"));
                }
            }
        }

        return failures;
    }

    /// <summary>Null when every feature of the kinds is reachable from the others under the door rules; otherwise what isn't.</summary>
    private static string? Connected(GenCanvas canvas, IReadOnlyList<string> kinds, JsonElement? emitDoors, bool avoidLockedDoors, bool throughDoors)
    {
        List<GenFeature> features = canvas.Features.Where(feature => kinds.Contains(feature.Kind)).ToList();
        foreach (string kind in kinds)
        {
            if (!features.Any(feature => feature.Kind == kind))
            {
                return $"no {kind} was placed.";
            }
        }

        GenFeature first = features[0];
        bool[] visited = ReachableFrom(canvas, emitDoors, first, avoidLockedDoors, throughDoors);
        string qualifier = !throughDoors
            ? " without crossing a door"
            : avoidLockedDoors ? " without crossing a locked door" : "";
        foreach (GenFeature feature in features.Skip(1))
        {
            if (!visited[(feature.Y * canvas.Width) + feature.X])
            {
                return $"the {feature.Kind} at ({feature.X}, {feature.Y}) can't be reached from the {first.Kind} at ({first.X}, {first.Y}){qualifier}.";
            }
        }

        return null;
    }

    private static bool CanCrossForReachability(GenCanvas canvas, JsonElement? emitDoors, (int X, int Y) from, (int X, int Y) to, bool avoidLockedDoors, bool throughDoors)
    {
        GenEdge? edge = canvas.EdgeBetween(from.X, from.Y, to.X, to.Y);
        if (edge == GenEdge.Wall)
        {
            return false;
        }

        if (edge is null && canvas.RegionWalls && canvas.RegionAt(from.X, from.Y) != canvas.RegionAt(to.X, to.Y))
        {
            return false;
        }

        if (edge is GenEdge marked && GenCanvas.IsOneWay(marked))
        {
            return GenCanvas.AllowsDirection(marked, from, to) && throughDoors;
        }

        if (edge == GenEdge.Secret)
        {
            return throughDoors;
        }

        if (edge == GenEdge.Door)
        {
            if (!throughDoors)
            {
                return false;
            }

            if (avoidLockedDoors && IsLockedDoor(emitDoors, canvas, from, to))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Null when all features exist, are reachable from the first normally, and every target feature sits behind at least one locked door from the first.</summary>
    private static string? SeparatedByLockedDoor(GenCanvas canvas, IReadOnlyList<string> kinds, JsonElement? emitDoors)
    {
        if (Connected(canvas, kinds, emitDoors, avoidLockedDoors: false, throughDoors: true) is string unreachable)
        {
            return unreachable;
        }

        List<GenFeature> firsts = canvas.Features.Where(feature => feature.Kind == kinds[0]).ToList();
        GenFeature origin = firsts[0];
        bool[] unlockedReachable = ReachableFrom(canvas, emitDoors, origin, avoidLockedDoors: true, throughDoors: true);
        foreach (string targetKind in kinds.Skip(1))
        {
            foreach (GenFeature feature in canvas.Features.Where(f => f.Kind == targetKind))
            {
                if (unlockedReachable[(feature.Y * canvas.Width) + feature.X])
                {
                    return $"the {feature.Kind} at ({feature.X}, {feature.Y}) can be reached from {origin.Kind} at ({origin.X}, {origin.Y}) without crossing a locked door.";
                }
            }
        }

        return null;
    }

    private static string? CheckKeyGroup(
        GenCanvas canvas,
        JsonElement? emitDoors,
        string keyKind,
        int requiredCount,
        string fromKind,
        string? toKind,
        bool behindLock,
        int spreadRegions)
    {
        GenFeature? origin = canvas.Features.FirstOrDefault(f => f.Kind == fromKind);
        if (origin is null)
        {
            return $"no '{fromKind}' feature was placed.";
        }

        if (toKind is not null)
        {
            if (behindLock)
            {
                if (SeparatedByLockedDoor(canvas, [fromKind, toKind], emitDoors) is string lockProblem)
                {
                    return lockProblem;
                }
            }
            else if (Connected(canvas, [fromKind, toKind], emitDoors, avoidLockedDoors: false, throughDoors: true) is string connProblem)
            {
                return connProblem;
            }
        }

        bool[] unlockedReachable = ReachableFrom(canvas, emitDoors, origin, avoidLockedDoors: true, throughDoors: true);
        List<GenFeature> reachableKeys = canvas.Features
            .Where(f => f.Kind == keyKind && unlockedReachable[(f.Y * canvas.Width) + f.X])
            .ToList();
        if (reachableKeys.Count < requiredCount)
        {
            return $"only {reachableKeys.Count} of {requiredCount} required '{keyKind}' placements are reachable from '{fromKind}' without crossing a locked door.";
        }

        if (spreadRegions > 1)
        {
            int distinctRegions = reachableKeys.Select(f => canvas.RegionAt(f.X, f.Y)).Where(r => r > 0).Distinct().Count();
            if (distinctRegions < spreadRegions)
            {
                return $"reachable '{keyKind}' placements span {distinctRegions} region(s), fewer than required spread_regions ({spreadRegions}).";
            }
        }

        return null;
    }

    private static bool[] ReachableFrom(GenCanvas canvas, JsonElement? emitDoors, GenFeature first, bool avoidLockedDoors, bool throughDoors)
    {
        bool[] visited = new bool[canvas.Width * canvas.Height];
        Queue<(int X, int Y)> frontier = new();
        if (canvas.Passable(first.X, first.Y))
        {
            visited[(first.Y * canvas.Width) + first.X] = true;
            frontier.Enqueue((first.X, first.Y));
        }

        while (frontier.Count > 0)
        {
            (int cx, int cy) = frontier.Dequeue();
            foreach ((int nx, int ny) in canvas.Orthogonal(cx, cy))
            {
                int nextIndex = (ny * canvas.Width) + nx;
                if (visited[nextIndex] || !canvas.Passable(nx, ny))
                {
                    continue;
                }

                if (!CanCrossForReachability(canvas, emitDoors, (cx, cy), (nx, ny), avoidLockedDoors, throughDoors))
                {
                    continue;
                }

                visited[nextIndex] = true;
                frontier.Enqueue((nx, ny));
            }
        }

        return visited;
    }

    private static int CountLockedDoors(GenCanvas canvas, JsonElement? emitDoors)
    {
        int count = 0;
        foreach (((int X, int Y) a, (int X, int Y) b, GenEdge edge) in canvas.MarkedEdges())
        {
            if (edge == GenEdge.Door && canvas.Passable(a.X, a.Y) && canvas.Passable(b.X, b.Y) && IsLockedDoor(emitDoors, canvas, a, b))
            {
                count++;
            }
        }

        return count;
    }

    private static bool IsLockedDoor(JsonElement? emitDoors, GenCanvas canvas, (int X, int Y) a, (int X, int Y) b)
    {
        JsonElement? edgeFields = canvas.EdgeFieldsBetween(a.X, a.Y, b.X, b.Y);
        if (edgeFields is null && emitDoors is null)
        {
            return false;
        }

        bool locked = true;
        if (emitDoors is JsonElement def && def.TryGetProperty("locked", out JsonElement defLocked) && defLocked.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            locked = defLocked.GetBoolean();
        }

        if (edgeFields is JsonElement specific && specific.TryGetProperty("locked", out JsonElement specLocked) && specLocked.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            locked = specLocked.GetBoolean();
        }

        return locked;
    }
}

/// <summary>
/// One layer running: its JSON, the canvas, its random scope, and its rules
/// evaluated against the canvas (dice draw from the layer's own keyed scope,
/// and per cell from that cell's).
/// </summary>
public sealed class LayerRun(RuleSet rules, Definition generator, string path, JsonElement json, GenCanvas canvas, GenRandom random, GenScope scope) : GenLayer
{
    private readonly Evaluator _layerEvaluator = new(rules, random.Dice());
    private readonly Dictionary<string, bool> _usesDice = new(StringComparer.Ordinal);

    public RuleSet Rules => rules;

    public override IDefinition Generator => generator;

    public override string Path => path;

    public override JsonElement Json => json;

    public override GenCanvas Canvas => canvas;

    public override GenRandom Random => random;

    public override IDefinition Reference(string fieldPath) => rules.Reference(generator, fieldPath);

    public override Value Value(string field, string fieldPath)
    {
        CompiledExpression expression = rules.Expression(generator, fieldPath);
        scope.Cell = null;
        return Located(generator, fieldPath, () => _layerEvaluator.Evaluate(expression, new Scope(null, null, Gen: scope)));
    }

    public override Value ValueAt(string field, int x, int y)
    {
        string fieldPath = $"{path}.{field}";
        CompiledExpression expression = rules.Expression(generator, fieldPath);
        if (!_usesDice.TryGetValue(field, out bool dice))
        {
            dice = UsesDice(expression.Root);
            _usesDice[field] = dice;
        }

        scope.Cell = (x, y);
        Evaluator evaluator = dice
            ? new Evaluator(rules, random.Dice(string.Create(CultureInfo.InvariantCulture, $"{field}.{x}.{y}")))
            : _layerEvaluator;
        return Located(generator, fieldPath, () => evaluator.Evaluate(expression, new Scope(null, null, Gen: scope)));
    }

    internal static T Located<T>(Definition owner, string path, Func<T> work)
    {
        try
        {
            return work();
        }
        catch (Exception exception) when (exception is ExpressionException or OverflowException)
        {
            string message = exception is OverflowException ? "A result is too large to be a number." : exception.Message;
            (string module, string file, string jsonPath) = owner.DiagnosticLocation(path);
            throw new RuleFailure(new ModuleDiagnostic("gen.evaluate", message, module, file, jsonPath));
        }
    }

    private static bool UsesDice(Expr expr) => expr switch
    {
        DiceLiteral => true,
        CallExpr call => call.Function.StartsWith("roll", StringComparison.Ordinal) || call.Arguments.Any(UsesDice),
        UnaryExpr unary => UsesDice(unary.Operand),
        BinaryExpr binary => UsesDice(binary.Left) || UsesDice(binary.Right),
        ConditionalExpr conditional => UsesDice(conditional.Condition) || UsesDice(conditional.Then) || UsesDice(conditional.Else),
        _ => false,
    };
}
