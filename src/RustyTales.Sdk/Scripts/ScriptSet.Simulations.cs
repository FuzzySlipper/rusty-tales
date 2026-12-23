using System.Text.Json;
using Jint;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk.Simulations;

namespace RustyTales.Sdk.Scripts;

/// <summary>The simulations modules declare in <c>scripts.simulations</c> and implement with <c>simulation(name, { wake })</c>.</summary>
public sealed partial class ScriptSet
{
    private const string RequestShape = "group.request(name, operation) takes an operation like { op: \"<name>\", ... } or an exported action like { action: \"module:name\", args: { ... } }";

    private readonly Dictionary<string, Simulation> _simulations;

    /// <summary>The simulation a loaded module declares as <paramref name="id"/> (<c>module:name</c>), or null.</summary>
    public Simulation? FindSimulation(string id) => _simulations.GetValueOrDefault(id);

    private Dictionary<string, Simulation> SimulationsOf(IEnumerable<ModuleScriptsLoaded> modules)
    {
        Dictionary<string, Simulation> all = new(StringComparer.Ordinal);
        foreach (ModuleScriptsLoaded module in modules)
        {
            foreach (ScriptSimulation declared in module.Declared.SimulationsOrEmpty)
            {
                string id = $"{module.Id}:{declared.Name}";
                all[id] = new Simulation(id, declared.State, declared.Message, wake => WakeGroup(module, declared, wake));
            }
        }

        return all;
    }

    private static void CheckSimulations(ModuleManifest manifest, ModuleScripts declared, Handlers handlers, DomainRegistry registry, List<ModuleDiagnostic> problems)
    {
        foreach (ScriptSimulation simulation in declared.SimulationsOrEmpty)
        {
            string at = $"$.scripts.simulations.{simulation.Name}";
            if (!handlers.Simulations.ContainsKey(simulation.Name))
            {
                problems.Add(new ModuleDiagnostic(
                    "script.missing-simulation",
                    $"Module '{manifest.Id}' declares simulation \"{simulation.Name}\" in module.json, but its scripts never implement it with simulation(\"{simulation.Name}\", {{ wake(group) {{ ... }} }}).",
                    manifest.Id,
                    manifest.ManifestPath,
                    at));
            }

            if (registry.Simulations.Any(taken => taken.Id == $"{manifest.Id}:{simulation.Name}"))
            {
                problems.Add(new ModuleDiagnostic(
                    "script.simulation-taken",
                    $"A domain of this tales already has a simulation '{manifest.Id}:{simulation.Name}'. Give the module's another name.",
                    manifest.Id,
                    manifest.ManifestPath,
                    at));
            }
        }

        foreach (string registered in handlers.Simulations.Keys)
        {
            if (declared.SimulationsOrEmpty.All(simulation => simulation.Name != registered))
            {
                problems.Add(new ModuleDiagnostic(
                    "script.undeclared-simulation",
                    $"The scripts implement simulation(\"{registered}\", ...), which is not declared under scripts.simulations in module.json. Declare it there: {ScriptSimulation.FormatDescription}.",
                    manifest.Id,
                    manifest.Source.Location));
            }
        }
    }

    private static void RegisterSimulations(Engine engine, Dictionary<string, JsValue> into)
    {
        Function(engine, "simulation", 2, args =>
        {
            string name = Text(args, 0, "simulation's name");
            JsValue second = Arg(args, 1);
            if (!second.IsObject() || second.IsArray() || second.IsCallable())
            {
                throw new ScriptValueException($"simulation(\"{name}\", {{ wake }}) needs an object with a wake(group) function");
            }

            ObjectInstance implementation = second.AsObject();
            RefuseUnknown(implementation, $"simulation(\"{name}\", {{ wake }})", "wake");
            JsValue wake = implementation.Get("wake");
            if (!wake.IsObject() || wake.AsObject() is not Jint.Native.Function.Function)
            {
                throw new ScriptValueException($"simulation(\"{name}\", {{ wake }}) needs a function for \"wake\"");
            }

            if (!into.TryAdd(name, wake))
            {
                throw new ScriptValueException($"simulation(\"{name}\", ...) is registered twice");
            }

            return JsValue.Undefined;
        });
    }

    private static void RefuseUnknown(ObjectInstance value, string what, params string[] known)
    {
        foreach (JsValue key in value.GetOwnPropertyKeys(Types.String))
        {
            if (value.GetOwnProperty(key).Enumerable && !known.Contains(key.AsString()))
            {
                throw new ScriptValueException($"{what} has unknown property '{key.AsString()}'; allowed properties: {string.Join(", ", known)}");
            }
        }
    }

    /// <summary>
    /// Runs a module's <c>wake(group)</c>. Its effects are queued on <paramref name="wake"/>, which runs them
    /// only when the whole wake is kept, so a wake that throws leaves nothing behind.
    /// </summary>
    private GroupResult WakeGroup(ModuleScriptsLoaded module, ScriptSimulation declared, GroupWake wake)
    {
        DomainContext context = wake.Context;
        List<PlayFact> readFacts = [];
        List<Func<DomainContext, bool>> effects = [];
        List<(string EventKey, JsonElement Payload)> postCommitEvents = [];
        GroupResult result;
        try
        {
            Engine engine = ScriptProgram.Open();
            Handlers handlers = Handlers.Install(engine);
            InstallCall(engine, HostInstallPolicy.Wake, context, module, effects, postCommitEvents, readContext: context.DetachedReadOnly(readFacts));
            module.Program.Run(engine);
            result = GroupResultOf(
                declared,
                engine.Call(handlers.Simulations[declared.Name], JsValue.Undefined, [GroupToScript(engine, module, wake, effects)]));
        }
        catch (Exception error) when (ScriptProgram.Describe(error) is string reason)
        {
            throw new GroupFailedException(reason);
        }

        foreach (PlayFact fact in readFacts)
        {
            wake.Then(() => context.Emit(fact));
        }

        foreach (Func<DomainContext, bool> effect in effects)
        {
            wake.Then(() => effect(context));
        }

        foreach ((string eventKey, JsonElement payload) in postCommitEvents)
        {
            wake.Then(() => DispatchExportedEvent(context, module.Id, eventKey, payload));
        }

        return result;
    }

    private static GroupResult GroupResultOf(ScriptSimulation declared, JsValue returned)
    {
        if (!returned.IsObject() || returned.IsArray() || returned.IsCallable())
        {
            throw new ScriptValueException($"wake must return {{ state, next? }}, but gave {returned}");
        }

        ObjectInstance result = returned.AsObject();
        RefuseUnknown(result, "what wake returned", "state", "next");
        JsonElement state = ScriptSchema.FromScript(result.Get("state"), declared.State, "state");
        JsValue next = result.Get("next");
        return new GroupResult(state, next.IsUndefined() || next.IsNull() ? null : CalendarTime(next, "next"));
    }

    /// <summary>A calendar time a script gave, taken up to the next whole millisecond so it is never early.</summary>
    private static long CalendarTime(JsValue value, string what)
    {
        double ms = value.IsNumber() ? value.AsNumber() : double.NaN;
        return ms is >= 0 and <= 9_007_199_254_740_991
            ? (long)Math.Ceiling(ms)
            : throw new ScriptValueException($"{what} must be a calendar time in milliseconds, 0 or more, but the script gave {value}");
    }

    private JsValue GroupToScript(Engine engine, ModuleScriptsLoaded module, GroupWake wake, List<Func<DomainContext, bool>> effects)
    {
        JsObject group = new(engine);
        group.Set("id", JsString.Create(wake.Id));
        group.Set("now", JsNumber.Create(wake.NowMs));
        group.Set("due", JsNumber.Create(wake.DueMs));
        group.Set("planned", wake.PlannedMs is long planned ? JsNumber.Create(planned) : JsValue.Null);
        group.Set("state", ScriptSchema.ToScript(engine, wake.State));
        group.Set("messages", FrozenList(engine, wake.Messages.Select(message => FrozenRecord(engine,
            ("at", JsNumber.Create(message.AtMs)),
            ("sent", JsNumber.Create(message.SentMs)),
            ("message", ScriptSchema.ToScript(engine, message.Body))))));
        group.Set("replies", FrozenList(engine, wake.Replies.Select(reply => FrozenRecord(engine,
            ("request", JsString.Create(reply.Request)),
            ("ok", reply.Ok ? JsBoolean.True : JsBoolean.False),
            ("reason", reply.Reason is string reason ? JsString.Create(reason) : JsValue.Null)))));
        group.Set("news", FrozenList(engine, wake.News.Select(news => FrozenRecord(engine,
            ("kind", JsString.Create(news.Kind)),
            ("at", JsNumber.Create(news.AtMs)),
            ("area", news.Area is string area ? JsString.Create(area) : JsValue.Null),
            ("characters", Texts(engine, news.Characters)),
            ("parties", Texts(engine, news.Parties))))));
        group.Set("roll", engine.GetValue("roll"));
        Method(engine, group, "draw", 3, args => JsNumber.Create(wake.Draw(
            Text(args, 0, "draw's purpose"),
            Whole(Arg(args, 1), "draw's min"),
            Whole(Arg(args, 2), "draw's max"))));
        Method(engine, group, "request", 2, args =>
        {
            Func<DomainContext, string?> apply = RequestOf(engine, module, wake, Arg(args, 1));
            Action ask = wake.Asking(Text(args, 0, "request's name"), apply);
            effects.Add(_ =>
            {
                ask();
                return true;
            });
            return JsValue.Undefined;
        });
        Freeze(engine, group);
        return group;
    }

    private static int Whole(JsValue value, string what)
    {
        double number = value.IsNumber() ? value.AsNumber() : double.NaN;
        return number >= int.MinValue && number <= int.MaxValue && number == Math.Floor(number)
            ? (int)number
            : throw new ScriptValueException($"{what} must be a whole number, but the script gave {value}");
    }

    private static void Method(Engine engine, JsObject on, string name, int length, Func<JsValue[], JsValue> body) =>
        on.Set(name, new Jint.Runtime.Interop.ClrFunction(engine, name, (_, args) => body(args), length));

    private static JsValue FrozenList(Engine engine, IEnumerable<JsValue> items)
    {
        JsArray list = new(engine, items.ToArray());
        Freeze(engine, list);
        return list;
    }

    private static JsValue Texts(Engine engine, IEnumerable<string> texts) => FrozenList(engine, texts.Select(text => (JsValue)JsString.Create(text)));

    private static JsValue FrozenRecord(Engine engine, params (string Name, JsValue Value)[] fields)
    {
        JsObject record = new(engine);
        foreach ((string name, JsValue value) in fields)
        {
            record.Set(name, value);
        }

        Freeze(engine, record);
        return record;
    }

    /// <summary>What a request asks for: a registered operation, or an exported action of a visible module.</summary>
    private Func<DomainContext, string?> RequestOf(Engine engine, ModuleScriptsLoaded module, GroupWake wake, JsValue wanted)
    {
        if (!wanted.IsObject() || wanted.IsArray() || wanted.IsCallable())
        {
            throw new ScriptValueException(RequestShape);
        }

        if (wanted.AsObject().Get("action").IsUndefined())
        {
            (ScriptOperation registered, JsonElement fields) = Operation(wanted);
            wake.WaitsForOthers |= registered.WaitsForOthers?.Invoke(wake, fields) == true;
            return context =>
            {
                int before = context.Facts.Count;
                SimulationsState all = context.State.Get(SimulationsSection.Instance);
                DefinitionType? outer = all.Requested;
                all.Requested = registered.Shape;
                try
                {
                    return ApplyOperation(context, module.Id, registered, fields)
                        ?? context.Facts.Skip(before).OfType<RefusedFact>().FirstOrDefault()?.Reason;
                }
                finally
                {
                    all.Requested = outer;
                }
            };
        }

        RefuseUnknown(wanted.AsObject(), "group.request's action", "action", "args");
        (ModuleScriptsLoaded target, ScriptExportAction action, string qualified) = ExportedAction(module, wanted.AsObject().Get("action"));
        JsonElement arguments = NormalizeOptionalSchemaArg(engine, wanted.AsObject().Get("args"), action.Params, $"action \"{qualified}\"'s args");
        return context =>
        {
            int before = context.Facts.Count;
            RunExportedAction(context, module.Id, target, action, qualified, arguments);
            string call = $"action {qualified}";
            return context.Facts.Skip(before)
                .Select(fact => fact switch
                {
                    ScriptRefusedFact refused when refused.Call == call => refused.Reason,
                    ScriptFailedFact failed when failed.Call == call => failed.Reason,
                    _ => null,
                })
                .FirstOrDefault(reason => reason is not null);
        };
    }

    /// <summary>
    /// The simulation a module's script calls <paramref name="name"/>: its own by local name, a visible module's as
    /// <c>module:name</c>, or a C# domain's that takes messages as <c>domain:name</c>.
    /// </summary>
    /// <exception cref="ScriptValueException">It names none the module can see.</exception>
    public Simulation SimulationFor(string moduleId, string name)
    {
        if (_registry.OpenSimulations.FirstOrDefault(builtIn => builtIn.Id == name) is Simulation found)
        {
            return found;
        }

        ModuleScriptsLoaded module = _byId[moduleId];
        string id = name.Contains(':', StringComparison.Ordinal) ? name : $"{moduleId}:{name}";
        string owner = id[..id.IndexOf(':', StringComparison.Ordinal)];
        if (!module.VisibleModules.Contains(owner))
        {
            throw new ScriptValueException($"simulation \"{name}\" belongs to module '{owner}', which '{moduleId}' does not directly require");
        }

        if (_simulations.TryGetValue(id, out Simulation? simulation))
        {
            return simulation;
        }

        IEnumerable<string> visible = _modules
            .Where(candidate => module.VisibleModules.Contains(candidate.Id))
            .SelectMany(candidate => candidate.Declared.SimulationsOrEmpty.Select(declared => candidate == module ? declared.Name : $"{candidate.Id}:{declared.Name}"))
            .Concat(_registry.OpenSimulations.Select(builtIn => builtIn.Id));
        throw new ScriptValueException($"\"{name}\" names no simulation; simulations: {Names(visible)}");
    }

    /// <summary>
    /// <c>send({ ... })</c>, which is the operation of that name and may also run in a wake, and the reads of
    /// another group. A read converts only the group, or the one field, it is asked for.
    /// </summary>
    private static void InstallGroups(
        ScriptHostInstaller host,
        ScriptSet? owner,
        DomainContext? context,
        ModuleScriptsLoaded? module,
        List<Func<DomainContext, bool>>? effects,
        DomainContext? effectContext,
        Action? onExternalRead)
    {
        Engine engine = host.Engine;
        host.Install("send", 1, ScriptFuncKind.WorldEffect, args =>
        {
            if (!Arg(args, 0).IsObject() || Arg(args, 0).IsArray())
            {
                throw new ScriptValueException("send(...) takes { simulation, group, at?, message }");
            }

            JsObject operation = new(engine);
            ObjectInstance given = Arg(args, 0).AsObject();
            foreach (JsValue key in given.GetOwnPropertyKeys(Types.String))
            {
                operation.Set(key, given.Get(key));
            }

            operation.Set("op", JsString.Create("send"));
            (ScriptOperation registered, JsonElement fields) = owner!.Operation(operation);
            effects!.Add(active => ApplyOperation(active, module!.Id, registered, fields) is null);
            return JsValue.Undefined;
        });
        host.Install("group_state", 2, ScriptFuncKind.Read, args =>
            Group(args, "group_state") is GroupState group ? ScriptSchema.ToScript(engine, group.State) : JsValue.Null);
        host.Install("group_value", 3, ScriptFuncKind.Read, args =>
        {
            GroupState? group = Group(args, "group_value");
            string field = Text(args, 2, "group_value's field");
            Simulation simulation = owner!.SimulationFor(module!.Id, Text(args, 0, "group_value's simulation"));
            if (simulation.State.Fields.All(declared => declared.Name != field))
            {
                throw new ScriptValueException($"group_value(..., \"{field}\") names no field of {simulation.Id}'s state; its fields are {Names(simulation.State.Fields.Select(declared => declared.Name))}");
            }

            return group is not null && group.State.TryGetProperty(field, out JsonElement value) ? ScriptSchema.ToScript(engine, value) : JsValue.Null;
        });
        host.Install("group_status", 2, ScriptFuncKind.Read, args =>
            Group(args, "group_status") is GroupState group
                ? FrozenRecord(engine,
                    ("now", JsNumber.Create(context!.CalendarMs)),
                    ("settled", JsNumber.Create(group.SettledMs)),
                    ("next", group.NextMs is long next ? JsNumber.Create(next) : JsValue.Null),
                    ("running", group.SetAside ? JsBoolean.False : JsBoolean.True))
                : JsValue.Null);
        host.Install("group_people", 2, ScriptFuncKind.Read, args =>
            Group(args, "group_people") is GroupState group
                ? FrozenRecord(engine,
                    ("characters", Texts(engine, group.Directs.Where(claim => !claim.Value.Party).Select(claim => claim.Key))),
                    ("parties", Texts(engine, group.Directs.Where(claim => claim.Value.Party).Select(claim => claim.Key))))
                : JsValue.Null);

        GroupState? Group(JsValue[] args, string call)
        {
            onExternalRead?.Invoke();
            Simulation simulation = owner!.SimulationFor(module!.Id, Text(args, 0, $"{call}'s simulation"));
            return context!.State.Get(SimulationsSection.Instance).Find(simulation.Id, Text(args, 1, $"{call}'s group"));
        }
    }
}
