using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jint;
using Jint.Native;
using Jint.Native.Array;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Descriptors;
using Jint.Runtime.Interop;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;

namespace RustyTales.Sdk.Scripts;

/// <summary>
/// The loaded modules' scripts, bound to the registered domains' script
/// surface. Each call (a hook, an event, a timer, a command, an exported
/// query or action) runs the module's compiled JavaScript in a fresh engine,
/// calls the handler, and then applies what it asked for, in order: state it
/// set, timers, operations, exported actions, lines it said, and post-commit
/// typed events. A call that fails applies nothing and reports a
/// <see cref="ScriptFailedFact"/>.
/// </summary>
public sealed partial class ScriptSet
{
    private const int MaxEventDepth = 8;

    private const int MaxCrossModuleDepth = 8;

    private readonly List<ModuleScriptsLoaded> _modules;

    private readonly Dictionary<string, ModuleScriptsLoaded> _byId;

    private readonly Dictionary<string, List<ModuleScriptsLoaded>> _hookChains;

    private readonly Dictionary<(string Verb, string Owner), List<(ModuleScriptsLoaded Module, string? RegisteredOwner)>> _commandExtensions;

    private readonly Dictionary<(string Verb, string GateKey), List<(ModuleScriptsLoaded Module, int FormIndex)>> _commandForms;

    private readonly List<ScriptCommandFormInfo> _commandFormCatalog;

    private readonly DomainRegistry _registry;

    private readonly Dictionary<(string Module, string View), CachedView> _viewCache = [];

    private int _eventDepth;

    private int _queryDepth;

    private int _actionDepth;


    private int _viewDepth;

    private static readonly ConditionalWeakTable<Engine, CharacterHandles> EngineHandles = [];

    private readonly Dictionary<string, (string Module, ScriptBehavior Behavior)> _behaviors;

    private ScriptSet(
        List<ModuleScriptsLoaded> modules,
        Dictionary<string, List<ModuleScriptsLoaded>> hookChains,
        Dictionary<(string Verb, string Owner), List<(ModuleScriptsLoaded Module, string? RegisteredOwner)>> commandExtensions,
        Dictionary<(string Verb, string GateKey), List<(ModuleScriptsLoaded Module, int FormIndex)>> commandForms,
        List<ScriptCommandFormInfo> commandFormCatalog,
        DomainRegistry registry,
        Dictionary<string, (string Module, ScriptBehavior Behavior)> behaviors)
    {
        _behaviors = behaviors;
        _modules = modules;
        _byId = modules.ToDictionary(module => module.Id, module => module, StringComparer.Ordinal);
        _hookChains = hookChains;
        _commandExtensions = commandExtensions;
        _commandForms = commandForms;
        _commandFormCatalog = commandFormCatalog;
        _registry = registry;
        _simulations = SimulationsOf(modules);
    }

    /// <summary>Module-added command syntax forms registered via <c>addCommandForm</c>, for <c>help</c> and <c>tales schema</c>.</summary>
    public IReadOnlyList<ScriptCommandFormInfo> CommandForms => _commandFormCatalog;

    /// <summary>Total fresh Jint evaluations performed by <c>project()</c> views on this <see cref="ScriptSet"/>.</summary>
    public int ViewEvaluationCount { get; private set; }

    /// <summary>
    /// A view's last result, the inputs it was computed from, and the modules whose exported queries it called
    /// with the state those modules had then (<see cref="QueryKey"/>).
    /// </summary>
    private sealed record CachedView(string InputKey, JsonElement? Value, bool BypassCache, IReadOnlyList<ModuleScriptsLoaded> Queried, string QueryKey);

    /// <summary>Whether <paramref name="moduleId"/> registered a pure <c>project()</c> view named <paramref name="viewName"/>.</summary>
    public bool HasView(string moduleId, string viewName) =>
        _byId.TryGetValue(moduleId, out ModuleScriptsLoaded? module) && module.Views.ContainsKey(viewName);

    /// <summary>Every registered <c>project()</c> view across loaded modules, in module load order then registration order.</summary>
    public IReadOnlyList<(string Module, string View)> AllViews()
    {
        List<(string Module, string View)> result = [];
        foreach (ModuleScriptsLoaded module in _modules)
        {
            foreach (string view in module.ViewOrder)
            {
                result.Add((module.Id, view));
            }
        }

        return result;
    }

    /// <summary>The modules with scripts, in load order.</summary>
    public IReadOnlyList<ModuleScriptsLoaded> Modules => _modules;

    /// <summary>
    /// The behavior every loaded module declares under <c>scripts.behaviors</c> with qualified ID
    /// <paramref name="qualifiedId"/> (<c>module:name</c>), from its manifest, so a packed module
    /// without its TypeScript still declares it; null when none does.
    /// </summary>
    public (string Module, ScriptBehavior Behavior)? FindBehavior(string qualifiedId) =>
        _behaviors.TryGetValue(qualifiedId, out (string Module, ScriptBehavior Behavior) found) ? found : null;

    /// <summary>The loaded scripted module with ID <paramref name="moduleId"/>, or null.</summary>
    public ModuleScriptsLoaded? FindModule(string moduleId) =>
        _byId.TryGetValue(moduleId, out ModuleScriptsLoaded? module) ? module : null;

    /// <summary>
    /// Asks the modules answering <paramref name="point"/> in dependent-first <c>requires</c>
    /// order (see <see cref="DomainRegistry.Ask{TQuery, TAnswer}"/>), stopping at the first
    /// non-<c>undefined</c> answer. Returning <c>undefined</c> discards all queued effects so a
    /// passing hook never leaks partial state or burned RNG draws.
    /// </summary>
    /// <summary>
    /// Runs every loaded module's script hook for <paramref name="point"/> in dependent-first
    /// <c>requires</c> order until one answers or a two-phase hook's <c>when</c> guard claims the
    /// invocation. Returns <see langword="true"/> when a script claimed the hook (either answering it
    /// or failing in an accepted two-phase <c>run</c>, in which case <paramref name="answer"/> is
    /// <see langword="null"/> and the caller must not fall through to lower-precedence handlers).
    /// </summary>
    internal bool Answer(DomainContext context, HookPoint point, object query, out object? answer)
    {
        answer = null;
        if (!_hookChains.TryGetValue(point.Name, out List<ModuleScriptsLoaded>? chain) || chain.Count == 0)
        {
            return false;
        }

        bool chained = chain.Count > 1;
        bool hasCsharpHook = _registry.Hooks.Any(hook => hook.Point == point);
        IReadOnlyList<(string Name, ScriptArg Value)> queryFields = point.QueryForScript(query);
        foreach (ModuleScriptsLoaded module in chain)
        {
            bool twoPhase = module.TwoPhaseHooks.Contains(point.Name);
            if (twoPhase)
            {
                bool matched = false;
                Call(context, module, $"hook {point.Name} (when)", handlers => handlers.Hooks[point.Name].When!, (engine, guard, state) =>
                {
                    JsValue decision = engine.Call(guard, JsValue.Undefined, [Fields(engine, queryFields), state]);
                    if (!decision.IsBoolean())
                    {
                        throw new ScriptValueException($"hook {point.Name}'s when guard must return a boolean, but gave {decision}");
                    }

                    matched = decision.AsBoolean();
                    return false;
                }, readOnly: $"hook {point.Name}'s when guard is read-only");
                if (!matched)
                {
                    continue;
                }
            }

            object? produced = null;
            bool answered = false;
            bool schemaFailed = false;
            string? noDiceReason = !point.ReadOnly && !twoPhase && (chained || hasCsharpHook || point.NullPasses || point.FalsePasses)
                ? $"{(chained ? "chained " : "")}single-function hook {point.Name} may pass to another handler or built-in fallback; use hook(\"{point.Name}\", {{ when, run }}) so a read-only when guard decides before run rolls dice"
                : null;
            Call(context, module, $"hook {point.Name}", handlers => handlers.Hooks[point.Name].Run, (engine, handler, state) =>
            {
                JsValue result = engine.Call(handler, JsValue.Undefined, [Fields(engine, queryFields), state]);
                bool isBlankPass = point.NullPasses && AllowsPlainString(point)
                    && result.IsString() && string.IsNullOrWhiteSpace(result.AsString());
                bool isPass = result.IsUndefined()
                    || (result.IsNull() && point.NullPasses)
                    || (result.IsBoolean() && !result.AsBoolean() && point.FalsePasses)
                    || isBlankPass;
                if (isPass)
                {
                    if (twoPhase)
                    {
                        string what = result.IsUndefined() ? "undefined" : result.IsNull() ? "null" : isBlankPass ? "a blank string" : "false";
                        throw new ScriptValueException($"hook {point.Name}'s run handler returned {what} after when() returned true; return false from when() to pass without running");
                    }

                    return false;
                }

                string said = $"hook {point.Name}'s answer";
                try
                {
                    if (point.AnswerSchema is ScriptSchemaType schema)
                    {
                        produced = result.IsNull() && point.AnswerMayBeNull
                            ? point.AnswerFromScript((JsonElement?)null)
                            : point.AnswerFromScript((JsonElement?)ScriptSchema.FromScript(result, schema, said, omitUndefined: true));
                    }
                    else
                    {
                        produced = point.AnswerFromScript(result.IsNull() && point.AnswerMayBeNull ? null : ScriptValues.FromScript(result, point.Answer, said));
                    }
                }
                catch (ScriptValueException)
                {
                    schemaFailed = true;
                    throw;
                }

                answered = true;
                return true;
            }, readOnly: point.ReadOnly ? $"hook {point.Name} is a query" : null, noDiceReason: noDiceReason);
            if (answered)
            {
                answer = produced;
                return true;
            }

            if (twoPhase || schemaFailed)
            {
                // Phase 1 (`when`) accepted ownership and Phase 2 (`run`) may have drawn dice
                // before failing, or a handler returned a non-passing answer that violated the
                // hook's schema. Surface the ScriptFailedFact without falling through to
                // lower-precedence script modules or C# hooks.
                answer = null;
                return true;
            }
        }

        return false;
    }

    private static bool AllowsPlainString(HookPoint point) =>
        point.AnswerSchema is null
            ? point.Answer == ExprType.Text
            : SchemaAllowsPlainString(point.AnswerSchema);

    private static bool SchemaAllowsPlainString(ScriptSchemaType schema) => schema switch
    {
        ScriptPrimitiveType { Kind: ScriptPrimitive.String } => true,
        ScriptUnionType union => union.Options.Any(SchemaAllowsPlainString),
        _ => false,
    };

    /// <summary>
    /// Shared two-phase read-only <c>decide</c> / effectful <c>run</c> dispatch used by
    /// <c>extendCommand</c>, <c>addCommandForm</c>, and attached behavior <c>verb</c> handlers.
    /// </summary>
    private bool TryRunDecideThenRun<TEntry>(
        DomainContext context,
        IEnumerable<TEntry> chain,
        Func<TEntry, ModuleScriptsLoaded?> moduleOf,
        Func<TEntry, string> decideCallName,
        Func<TEntry, string> runCallName,
        Func<TEntry, string> readOnlyReason,
        Func<TEntry, string> decisionLabel,
        string apiName,
        Func<TEntry, string> runErrorPrefix,
        Func<TEntry, Handlers, JsValue> decideHandlerOf,
        Func<TEntry, Handlers, JsValue> runHandlerOf,
        Func<TEntry, Engine, JsValue, JsValue[]> decideArgsOf,
        Func<TEntry, Engine, JsValue, JsValue[]> runArgsOf,
        out bool costsTime,
        Func<TEntry, Action<Engine, List<Func<DomainContext, bool>>, DomainContext, DomainContext>?>? prepareDecide = null,
        Func<TEntry, Action<Engine, List<Func<DomainContext, bool>>, DomainContext, DomainContext>?>? prepareRun = null,
        Action<TEntry>? beforeRun = null,
        Action<TEntry>? afterRun = null)
    {
        costsTime = false;
        foreach (TEntry entry in chain)
        {
            if (moduleOf(entry) is not ModuleScriptsLoaded module)
            {
                continue;
            }

            string decisionKind = "pass";
            string? refuseReason = null;
            Call(
                context,
                module,
                decideCallName(entry),
                handlers => decideHandlerOf(entry, handlers),
                (engine, decideFn, state) =>
                {
                    JsValue raw = engine.Call(decideFn, JsValue.Undefined, decideArgsOf(entry, engine, state));
                    (decisionKind, refuseReason) = ParseCommandExtensionDecision(raw, decisionLabel(entry), apiName);
                    return false;
                },
                readOnly: readOnlyReason(entry),
                prepare: prepareDecide?.Invoke(entry));

            if (decisionKind == "pass")
            {
                continue;
            }

            if (decisionKind == "refuse")
            {
                context.Emit(new RefusedFact(refuseReason!));
                costsTime = false;
                return true;
            }

            beforeRun?.Invoke(entry);
            string? runRefusal = null;
            bool mutated = Call(
                context,
                module,
                runCallName(entry),
                handlers => runHandlerOf(entry, handlers),
                (engine, runFn, state) =>
                {
                    JsValue result = engine.Call(runFn, JsValue.Undefined, runArgsOf(entry, engine, state));
                    if (!result.IsUndefined() && !result.IsNull())
                    {
                        runRefusal = result.IsString()
                            ? result.AsString()
                            : throw new ScriptValueException($"{runErrorPrefix(entry)} returns nothing, or a text refusing it, but gave {result}");
                    }

                    return runRefusal is null;
                },
                prepare: prepareRun?.Invoke(entry));
            afterRun?.Invoke(entry);
            if (runRefusal is not null)
            {
                context.Emit(new RefusedFact(runRefusal));
                costsTime = false;
            }
            else
            {
                costsTime = mutated;
            }

            return true;
        }

        return false;
    }

    private static JsArray FrozenWords(Engine engine, IReadOnlyList<string> words)
    {
        JsArray said = new(engine, words.Select(word => (JsValue)new JsString(word)).ToArray());
        Freeze(engine, said);
        return said;
    }

    /// <summary>
    /// Runs any two-phase script verb extensions registered via <c>extendCommand(verb, { owner?, decide, run })</c>
    /// matching <paramref name="matchedOwner"/> in dependent-first <c>requires</c> order. Phase 1 (<c>decide</c>)
    /// is strictly read-only and dice-free; Phase 2 (<c>run</c>) executes only when <c>decide</c> returns
    /// <c>"take"</c>. Returns <see langword="false"/> when every extension passed (leaving built-in command
    /// output, RNG, and turn cost untouched).
    /// </summary>
    public bool TryRunCommandExtension(IReadOnlyList<string> words, string matchedOwner, DomainContext context, out bool costsTime)
    {
        costsTime = false;
        string verb = words.Count == 0 ? "" : words[0].ToLowerInvariant();
        if (!_commandExtensions.TryGetValue((verb, matchedOwner), out List<(ModuleScriptsLoaded Module, string? RegisteredOwner)>? chain) || chain.Count == 0)
        {
            return false;
        }

        return TryRunDecideThenRun(
            context,
            chain,
            entry => entry.Module,
            _ => $"extendCommand {verb} (decide)",
            _ => $"extendCommand {verb} (run)",
            _ => $"extendCommand(\"{verb}\") decide phase is read-only",
            _ => verb,
            "extendCommand",
            _ => $"extendCommand(\"{verb}\") run handler",
            (entry, handlers) => handlers.CommandExtensions[(verb, entry.RegisteredOwner)].Decide,
            (entry, handlers) => handlers.CommandExtensions[(verb, entry.RegisteredOwner)].Run,
            (_, engine, state) => [FrozenWords(engine, words), state, new JsString(matchedOwner)],
            (_, engine, state) => [FrozenWords(engine, words), state, new JsString(matchedOwner)],
            out costsTime);
    }

    /// <summary>
    /// Runs any module-added command syntax forms registered via <c>addCommandForm(verb, { syntax, description, gate?, decide, run })</c>
    /// when no built-in form of <paramref name="words"/>[0] matched, scoped to <paramref name="activeGateId"/>
    /// (null when no <see cref="CommandGate"/> is open). Uses the same two-phase read-only <c>decide</c> and
    /// effectful <c>run</c> semantics as <c>extendCommand</c>; returning <c>"pass"</c> leaves fallback behavior,
    /// RNG, and turn cost untouched.
    /// </summary>
    public bool TryRunCommandForm(IReadOnlyList<string> words, string? activeGateId, DomainContext context, out bool costsTime)
    {
        costsTime = false;
        string verb = words.Count == 0 ? "" : words[0].ToLowerInvariant();
        string gateKey = activeGateId ?? "";
        if (!_commandForms.TryGetValue((verb, gateKey), out List<(ModuleScriptsLoaded Module, int FormIndex)>? chain) || chain.Count == 0)
        {
            return false;
        }

        JsValue GateArg() => activeGateId is null ? JsValue.Null : new JsString(activeGateId);
        return TryRunDecideThenRun(
            context,
            chain,
            entry => entry.Module,
            _ => $"addCommandForm {verb} (decide)",
            _ => $"addCommandForm {verb} (run)",
            _ => $"addCommandForm(\"{verb}\") decide phase is read-only",
            _ => verb,
            "addCommandForm",
            _ => $"addCommandForm(\"{verb}\") run handler",
            (entry, handlers) => handlers.CommandForms[entry.FormIndex].Decide,
            (entry, handlers) => handlers.CommandForms[entry.FormIndex].Run,
            (_, engine, state) => [FrozenWords(engine, words), state, GateArg()],
            (_, engine, state) => [FrozenWords(engine, words), state, GateArg()],
            out costsTime);
    }

    private static (string Kind, string? Reason) ParseCommandExtensionDecision(JsValue raw, string verb, string apiName = "extendCommand")
    {
        if (raw.IsString())
        {
            string text = raw.AsString();
            if (text is "pass" or "take")
            {
                return (text, null);
            }

            throw new ScriptValueException($"{apiName}(\"{verb}\") decide returned '{text}'; expected \"pass\", \"take\", or {{ kind: \"refuse\", reason }}");
        }

        if (raw.IsObject() && !raw.IsArray() && !raw.IsCallable())
        {
            ObjectInstance obj = raw.AsObject();
            JsValue kindVal = obj.Get("kind");
            if (!kindVal.IsString())
            {
                throw new ScriptValueException($"{apiName}(\"{verb}\") decide object needs a string \"kind\": \"pass\", \"take\", or \"refuse\"");
            }

            string kind = kindVal.AsString();
            foreach (JsValue propKey in obj.GetOwnPropertyKeys(Types.String))
            {
                if (!obj.GetOwnProperty(propKey).Enumerable)
                {
                    continue;
                }

                string propName = propKey.AsString();
                if (propName != "kind" && !(kind == "refuse" && propName == "reason"))
                {
                    throw new ScriptValueException($"{apiName}(\"{verb}\") decide object has unknown property '{propName}' for kind '{kind}'");
                }
            }

            if (kind is "pass" or "take")
            {
                return (kind, null);
            }

            if (kind == "refuse")
            {
                JsValue reasonVal = obj.Get("reason");
                if (!reasonVal.IsString() || string.IsNullOrWhiteSpace(reasonVal.AsString()))
                {
                    throw new ScriptValueException($"{apiName}(\"{verb}\") decide {{ kind: \"refuse\", reason }} requires a non-empty string reason");
                }

                return ("refuse", reasonVal.AsString());
            }

            throw new ScriptValueException($"{apiName}(\"{verb}\") decide object has unknown kind '{kind}'; expected \"pass\", \"take\", or \"refuse\"");
        }

        throw new ScriptValueException($"{apiName}(\"{verb}\") decide must return \"pass\", \"take\", or {{ kind: \"refuse\", reason }}, but gave {raw}");
    }

    /// <summary>
    /// Runs the script command the words start with, if a loaded module's
    /// script registered one: the handler gets the words and the state, and a
    /// text it returns refuses the command with that reason. False when no
    /// script command has the verb.
    /// </summary>
    public bool TryRunCommand(IReadOnlyList<string> words, DomainContext context) => TryRunCommand(words, context, out _);

    /// <summary>Whether <paramref name="verb"/> is a loaded script command declared with <c>{ costs_time: false }</c> (zero exploration turns, zero dice, zero command-counter advance).</summary>
    public bool IsZeroCostCommand(string verb) =>
        !string.IsNullOrWhiteSpace(verb) && _modules.Any(module => module.ZeroCostCommands.Contains(verb.ToLowerInvariant()));

    /// <summary>
    /// Runs a module script command, setting <paramref name="mutated"/> to <see langword="true"/>
    /// only when the handler committed at least one state mutation, timer, operation, exported action,
    /// or exported event (so pure <c>say(...)</c> inspection commands and <c>{ costs_time: false }</c>
    /// UI commands do not consume active time).
    /// </summary>
    public bool TryRunCommand(IReadOnlyList<string> words, DomainContext context, out bool mutated)
    {
        mutated = false;
        string verb = words.Count == 0 ? "" : words[0].ToLowerInvariant();
        ModuleScriptsLoaded? module = _modules.FirstOrDefault(candidate => candidate.Commands.Contains(verb));
        if (module is null)
        {
            return false;
        }

        bool zeroCost = module.ZeroCostCommands.Contains(verb);
        string? refusal = null;
        mutated = Call(context, module, $"command {verb}", handlers => handlers.Commands[verb], (engine, handler, state) =>
        {
            JsArray said = new(engine, words.Select(word => (JsValue)new JsString(word)).ToArray());
            Freeze(engine, said);
            JsValue result = engine.Call(handler, JsValue.Undefined, [said, state]);
            if (!result.IsUndefined() && !result.IsNull())
            {
                refusal = result.IsString() ? result.AsString() : throw new ScriptValueException($"command {verb}'s handler returns nothing, or a text refusing it, but gave {result}");
            }

            return refusal is null;
        }, zeroCostReason: zeroCost ? $"command(\"{verb}\", ..., {{ costs_time: false }}) is a zero-cost UI/inspection command" : null);
        if (refusal is not null)
        {
            context.Emit(new RefusedFact(refusal));
            mutated = false;
        }
        else if (zeroCost)
        {
            mutated = false;
        }

        return true;
    }

    /// <summary>Whether a loaded module's script answers <paramref name="point"/>.</summary>
    public bool Answers(HookPoint point) => _modules.Any(module => module.Hooks.Contains(point.Name));

    /// <summary>Whether a loaded module's script listens to <paramref name="point"/>.</summary>
    public bool Listens(EventPoint point) => _modules.Any(module => module.Events.Contains(point.Name));

    /// <summary>Runs every module's script handler of <paramref name="point"/>, in load order.</summary>
    internal void Raise(DomainContext context, EventPoint point, IReadOnlyList<(string Name, ScriptArg Value)> fields)
    {
        List<ModuleScriptsLoaded> targets = _modules.Where(candidate => candidate.Events.Contains(point.Name)).ToList();
        RaiseTargets(context, point, fields, targets, 0);
    }

    private void RaiseTargets(
        DomainContext context,
        EventPoint point,
        IReadOnlyList<(string Name, ScriptArg Value)> fields,
        IReadOnlyList<ModuleScriptsLoaded> targets,
        int startIndex)
    {
        for (int i = startIndex; i < targets.Count; i++)
        {
            if (context.IsPageWaitPaused)
            {
                int deferredIndex = i;
                context.DeferAfterPageWait(next => RaiseTargets(next, point, fields, targets, deferredIndex));
                return;
            }

            ModuleScriptsLoaded module = targets[i];
            Call(context, module, $"on {point.Name}", handlers => handlers.Events[point.Name], (engine, handler, state) =>
                engine.Call(handler, JsValue.Undefined, [Fields(engine, fields), state]));
            if (context.IsPageWaitPaused && i + 1 < targets.Count)
            {
                int nextIndex = i + 1;
                context.DeferAfterPageWait(next => RaiseTargets(next, point, fields, targets, nextIndex));
                return;
            }
        }
    }

    /// <summary>Dispatches a declared typed exported event (<c>emitEvent(name, payload)</c>) after the emitting handler commits.</summary>
    private bool DispatchExportedEvent(DomainContext context, string senderModule, string eventKey, JsonElement payload)
    {
        List<ModuleScriptsLoaded> targets = _modules.Where(candidate => candidate.ExportedEvents.Contains(eventKey)).ToList();
        return DispatchExportedEventTargets(context, senderModule, eventKey, payload, targets, 0);
    }

    private bool DispatchExportedEventTargets(
        DomainContext context,
        string senderModule,
        string eventKey,
        JsonElement payload,
        IReadOnlyList<ModuleScriptsLoaded> targets,
        int startIndex)
    {
        if (_eventDepth >= MaxEventDepth)
        {
            context.Emit(new ScriptFailedFact(senderModule, $"emitEvent {eventKey}", $"event dispatch exceeded max recursion depth ({MaxEventDepth})"));
            return false;
        }

        bool mutated = false;
        _eventDepth++;
        try
        {
            for (int i = startIndex; i < targets.Count; i++)
            {
                if (context.IsPageWaitPaused)
                {
                    int deferredIndex = i;
                    context.DeferAfterPageWait(next => DispatchExportedEventTargets(next, senderModule, eventKey, payload, targets, deferredIndex));
                    break;
                }

                ModuleScriptsLoaded target = targets[i];
                mutated |= Call(context, target, $"on {eventKey}", handlers => handlers.Events[eventKey], (engine, handler, state) =>
                {
                    engine.Call(handler, JsValue.Undefined, [ScriptSchema.ToScript(engine, payload), state]);
                    return true;
                });
                if (context.IsPageWaitPaused && i + 1 < targets.Count)
                {
                    int nextIndex = i + 1;
                    context.DeferAfterPageWait(next => DispatchExportedEventTargets(next, senderModule, eventKey, payload, targets, nextIndex));
                    break;
                }
            }
        }
        finally
        {
            _eventDepth--;
        }

        return mutated;
    }

    /// <summary>The exported action a script names, <c>module:name</c>.</summary>
    private (ModuleScriptsLoaded Target, ScriptExportAction Action, string Qualified) ExportedAction(ModuleScriptsLoaded caller, JsValue name)
    {
        string qualified = Text([name], 0, "action's name");
        (ModuleScriptsLoaded target, string actionName) = ResolveExportTarget(caller, qualified, "action");
        ScriptExportAction? declared = target.Declared.ExportsOrEmpty.Actions.FirstOrDefault(action => action.Name == actionName);
        return declared is not null && target.ExportedActions.Contains(actionName)
            ? (target, declared, qualified)
            : throw new ScriptValueException($"action(\"{qualified}\", ...) names no exported action of '{target.Id}'; actions: {Names(target.Declared.ExportsOrEmpty.Actions.Select(action => action.Name))}");
    }

    /// <summary>The operation a script's object names, with its fields checked against that operation's shape.</summary>
    private (ScriptOperation Registered, JsonElement Fields) Operation(JsValue operation)
    {
        using JsonDocument document = JsonDocument.Parse(operation.IsObject() && !operation.IsArray() ? OperationJson(operation) : "null");
        string name = document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String
            ? op.GetString()!
            : throw new ScriptValueException("op(...) takes an operation object like { op: \"<name>\", ... }");
        ScriptOperation registered = _registry.ScriptOperations.FirstOrDefault(candidate => candidate.Shape.Name == name)
            ?? throw new ScriptValueException($"op \"{name}\" isn't a registered operation; operations: {Names(_registry.ScriptOperations.Select(candidate => candidate.Shape.Name))}");
        if (Kernel.Definitions.Field.ShapeError(registered.Shape.Fields, document.RootElement, tag: "op") is string wrong)
        {
            throw new ScriptValueException($"op {name}: {wrong}.");
        }

        return (registered, document.RootElement.Clone());
    }

    /// <summary>Applies an operation for a module's script, reporting what became of it; returns why it wasn't done, or null.</summary>
    private static string? ApplyOperation(DomainContext context, string moduleId, ScriptOperation registered, JsonElement fields)
    {
        string name = registered.Shape.Name;
        context.Emit(new ScriptOperationFact(moduleId, name, fields.GetRawText()));
        string? outerModule = context.OperatingModule;
        context.OperatingModule = moduleId;
        try
        {
            registered.Apply(context, fields);
            return null;
        }
        catch (ScriptValueException mistaken)
        {
            context.Emit(new ScriptFailedFact(moduleId, $"op {name}", mistaken.Message));
            return mistaken.Message;
        }
        catch (ScriptRefusedException refused)
        {
            context.Emit(new ScriptRefusedFact(moduleId, $"op {name}", refused.Message));
            return refused.Message;
        }
        finally
        {
            context.OperatingModule = outerModule;
        }
    }

    /// <summary>Runs one queued exported cross-module action against the owning module's committed state.</summary>
    private bool RunExportedAction(DomainContext context, string callerModule, ModuleScriptsLoaded targetModule, ScriptExportAction decl, string qualifiedName, JsonElement args)
    {
        if (_actionDepth >= MaxCrossModuleDepth)
        {
            context.Emit(new ScriptFailedFact(callerModule, $"action {qualifiedName}", $"action dispatch exceeded max recursion depth ({MaxCrossModuleDepth})"));
            return false;
        }

        context.Emit(new ScriptActionFact(callerModule, qualifiedName, args.GetRawText()));
        _actionDepth++;
        try
        {
            string? refusal = null;
            bool mutated = Call(context, targetModule, $"action {qualifiedName}", handlers => handlers.ExportedActions[decl.Name], (engine, handler, state) =>
            {
                JsValue result = engine.Call(handler, JsValue.Undefined, [ScriptSchema.ToScript(engine, args), state]);
                if (!result.IsUndefined() && !result.IsNull())
                {
                    refusal = result.IsString()
                        ? result.AsString()
                        : throw new ScriptValueException($"exported action {qualifiedName}'s handler returns nothing, or a text refusing it, but gave {result}");
                }

                return refusal is null;
            });
            if (refusal is not null)
            {
                context.Emit(new ScriptRefusedFact(targetModule.Id, $"action {qualifiedName}", refusal));
                return false;
            }

            return mutated;
        }
        finally
        {
            _actionDepth--;
        }
    }

    /// <summary>Executes a pure, synchronous, read-only exported query in a fresh engine for <paramref name="targetModule"/>.</summary>
    private JsonElement RunExportedQuery(
        DomainContext context,
        ModuleScriptsLoaded targetModule,
        ScriptExportQuery decl,
        string qualifiedName,
        JsonElement args,
        Action? onExternalRead = null)
    {
        if (_queryDepth >= MaxCrossModuleDepth)
        {
            throw new ScriptValueException($"query(\"{qualifiedName}\", ...) exceeded max recursion depth ({MaxCrossModuleDepth})");
        }

        _queryDepth++;
        try
        {
            DomainContext queryContext = context.WithoutDice();
            List<Func<DomainContext, bool>> noEffects = [];
            List<(string EventKey, JsonElement Payload)> noEvents = [];
            return WithRuntime(
                targetModule,
                HostInstallPolicy.ReadOnly($"exported query {qualifiedName} is read-only"),
                queryContext,
                noEffects,
                noEvents,
                (engine, handlers) =>
                {
                    JsValue result = engine.Call(handlers.ExportedQueries[decl.Name], JsValue.Undefined, [ScriptSchema.ToScript(engine, args), State(engine, queryContext, targetModule)]);
                    return ScriptSchema.FromScript(result, decl.Returns, $"query {qualifiedName}'s return value");
                },
                onExternalRead: onExternalRead);
        }
        catch (Exception error) when (ScriptProgram.Describe(error) is string reason)
        {
            throw new ScriptValueException($"query \"{qualifiedName}\" failed: {reason}");
        }
        finally
        {
            _queryDepth--;
        }
    }

    /// <summary>
    /// Evaluates every loaded module's registered <c>project()</c> views into a <see cref="JsonObject"/>
    /// keyed by <c>"&lt;module&gt;:&lt;view&gt;"</c>, or null when no loaded module registers any view.
    /// </summary>
    public JsonNode? ProjectAllViews(DomainContext context)
    {
        bool anyView = false;
        JsonObject views = [];
        foreach (ModuleScriptsLoaded module in _modules)
        {
            foreach (string viewName in module.ViewOrder)
            {
                anyView = true;
                JsonElement? data = ProjectView(context, module, viewName);
                views[$"{module.Id}:{viewName}"] = data is JsonElement ok ? ScriptSchema.ToJsonNode(ok) : null;
            }
        }

        return anyView ? views : null;
    }

    /// <summary>
    /// Evaluates a single module's pure, read-only <c>project()</c> view.
    /// <para>
    /// Caching &amp; invalidation contract (informed by the #11932 Day-1 Delver Jint benchmark:
    /// 0.15 ms p50 for 1,080-line <c>delver-campaign</c>, 0.23 ms p50 for 840-line <c>delver-rules</c>):
    /// a view that reads only its own <c>state</c>, declared domain <c>reads</c> slices, and
    /// immutable <c>def()</c>/<c>defs()</c> is cached by <c>(ownState, declaredReads)</c>.
    /// An exported <c>query()</c> it calls adds the queried module's own state to that key, so a
    /// ruleset-only change (e.g. a reputation discount while campaign state, <c>balances</c> and
    /// <c>party</c> stay the same) evaluates the view again. Whenever the view, or a query it calls,
    /// reads anything else (<c>read()</c>, a domain or world query, a query from inside a query),
    /// caching is skipped.
    /// </para>
    /// <para>
    /// #11938 measured why the query case is cached: the Game projects every view on each publish,
    /// which in a continuous area is every step the party moves, and Delver's camp shop view (which
    /// calls <c>delver-rules:shop_discount</c>) cost about 2 ms each time with nothing it reads changed.
    /// </para>
    /// </summary>
    public JsonElement? ProjectView(DomainContext context, string moduleId, string viewName)
    {
        return _byId.TryGetValue(moduleId, out ModuleScriptsLoaded? module) && module.Views.ContainsKey(viewName)
            ? ProjectView(context, module, viewName)
            : null;
    }

    private JsonElement? ProjectView(DomainContext context, ModuleScriptsLoaded module, string viewName)
    {
        if (_viewDepth > 0)
        {
            context.Emit(new ScriptFailedFact(module.Id, $"project {viewName}", $"re-entrant project(\"{viewName}\") view evaluation is not allowed"));
            return null;
        }

        DomainContext viewContext = context.WithoutDice();
        IReadOnlyList<string> declaredReads = module.Views[viewName];
        StringBuilder keyBuilder = new();
        foreach (ScriptStateField field in module.Declared.State)
        {
            keyBuilder.Append(field.Name).Append('=').Append(Field(viewContext, module, field.Name).GetRawText()).Append('\0');
        }

        List<(string Key, JsonNode? Node)> snapshots = [];
        foreach (string sliceKey in declaredReads)
        {
            ProjectionSlice slice = _registry.Slices.First(candidate => candidate.Key == sliceKey);
            JsonNode? projected = slice.Project(viewContext);
            snapshots.Add((sliceKey, projected));
            keyBuilder.Append(sliceKey).Append('=').Append(projected?.ToJsonString() ?? "null").Append('\0');
        }

        string inputKey = keyBuilder.ToString();
        (string, string) cacheKey = (module.Id, viewName);
        if (_viewCache.TryGetValue(cacheKey, out CachedView? cached)
            && !cached.BypassCache
            && string.Equals(cached.InputKey, inputKey, StringComparison.Ordinal)
            && string.Equals(cached.QueryKey, QueryKey(viewContext, cached.Queried), StringComparison.Ordinal))
        {
            return cached.Value;
        }

        ViewEvaluationCount++;
        bool bypassCache = false;
        List<ModuleScriptsLoaded> queried = [];
        _viewDepth++;
        try
        {
            List<Func<DomainContext, bool>> noEffects = [];
            List<(string EventKey, JsonElement Payload)> noEvents = [];
            JsonElement? result = WithRuntime(
                module,
                HostInstallPolicy.ProjectView(viewName),
                viewContext,
                noEffects,
                noEvents,
                (engine, handlers) =>
                {
                    JsObject readsObj = new(engine);
                    foreach ((string sliceKey, JsonNode? node) in snapshots)
                    {
                        readsObj.DefineOwnProperty(sliceKey, new PropertyDescriptor(JsonNodeToScript(engine, node), writable: true, enumerable: true, configurable: true));
                    }

                    readsObj.PreventExtensions();
                    Freeze(engine, readsObj);

                    JsValue rawResult = engine.Call(handlers.Views[viewName], JsValue.Undefined, [State(engine, viewContext, module), readsObj]);
                    return rawResult.IsUndefined() || rawResult.IsNull()
                        ? (JsonElement?)null
                        : ScriptSchema.FromScriptUntyped(rawResult, $"project(\"{viewName}\") result");
                },
                onExternalRead: () => bypassCache = true,
                onQuery: target =>
                {
                    if (!queried.Contains(target))
                    {
                        queried.Add(target);
                    }
                });
            _viewCache[cacheKey] = new CachedView(inputKey, result, bypassCache, queried, QueryKey(viewContext, queried));
            return result;
        }
        catch (Exception error) when (ScriptProgram.Describe(error) is string reason)
        {
            context.Emit(new ScriptFailedFact(module.Id, $"project {viewName}", reason));
            return null;
        }
        finally
        {
            _viewDepth--;
        }
    }

    /// <summary>The declared state of each module in <paramref name="queried"/>, as one string to compare.</summary>
    private static string QueryKey(DomainContext context, IReadOnlyList<ModuleScriptsLoaded> queried)
    {
        if (queried.Count == 0)
        {
            return "";
        }

        StringBuilder key = new();
        foreach (ModuleScriptsLoaded target in queried)
        {
            key.Append(target.Id).Append('\0');
            foreach (ScriptStateField field in target.Declared.State)
            {
                key.Append(field.Name).Append('=').Append(Field(context, target, field.Name).GetRawText()).Append('\0');
            }
        }

        return key.ToString();
    }

    /// <summary>The earliest pending script or behavior timer on the simulation clock.</summary>
    public long? NextTimerMs(DomainContext context)
    {
        ScriptState all = context.State.Get(ScriptsSection.Instance);
        long? earliest = null;
        foreach (ModuleScriptsLoaded module in _modules)
        {
            if (all.Modules.TryGetValue(module.Id, out ModuleScriptState? state))
            {
                foreach (ScriptTimer timer in state.Timers)
                {
                    earliest = earliest is null ? timer.AtMs : Math.Min(earliest.Value, timer.AtMs);
                }
            }
        }

        foreach (SortedDictionary<string, BehaviorInstanceState> byBehavior in all.Behaviors.Values)
        {
            foreach (BehaviorInstanceState instance in byBehavior.Values)
            {
                foreach (ScriptTimer timer in instance.Timers)
                {
                    earliest = earliest is null ? timer.AtMs : Math.Min(earliest.Value, timer.AtMs);
                }
            }
        }

        return earliest;
    }

    /// <summary>
    /// Fires all timers due by <paramref name="untilMs"/> in global chronological order across
    /// all loaded modules, breaking same-<see cref="ScriptTimer.AtMs"/> ties deterministically by
    /// <c>(module load order, in-module insertion order)</c>. Live presence is re-checked before
    /// firing each timer so same-tick cancellation or tag replacement prevents a stale timer from
    /// firing. This call takes one snapshot; the clock asks again after the pass so newly
    /// scheduled work that is still within the advance runs at its own due time.
    /// </summary>
    /// <param name="beginning">Called before each timer, so that what one begins isn't taken for part of another.</param>
    public void RunTimers(DomainContext context, long untilMs, Action? beginning = null)
    {
        ScriptState all = context.State.Get(ScriptsSection.Instance);
        List<DueTimer> due = [];
        for (int moduleIndex = 0; moduleIndex < _modules.Count; moduleIndex++)
        {
            ModuleScriptsLoaded module = _modules[moduleIndex];
            ModuleScriptState state = all.Of(module.Id);
            Dictionary<(string Name, long AtMs), int> ordinals = [];
            foreach (ScriptTimer timer in state.Timers)
            {
                (string, long) key = (timer.Name, timer.AtMs);
                int ordinal = ordinals.GetValueOrDefault(key);
                ordinals[key] = ordinal + 1;
                if (timer.AtMs <= untilMs)
                {
                    string identity = TimerIdentity("module", module.Id, timer, ordinal);
                    due.Add(new DueTimer(timer, module, state, null, identity));
                }
            }
        }

        // Behavior instance timers come after module timers due at the same time, by owner key, then behavior, then insertion.
        foreach (SortedDictionary<string, BehaviorInstanceState> byBehavior in all.Behaviors.Values)
        {
            foreach (BehaviorInstanceState instance in byBehavior.Values)
            {
                Dictionary<(string Name, long AtMs), int> ordinals = [];
                foreach (ScriptTimer timer in instance.Timers)
                {
                    (string, long) key = (timer.Name, timer.AtMs);
                    int ordinal = ordinals.GetValueOrDefault(key);
                    ordinals[key] = ordinal + 1;
                    if (timer.AtMs <= untilMs)
                    {
                        string identity = TimerIdentity(instance.Owner, instance.Behavior, timer, ordinal);
                        due.Add(new DueTimer(timer, null, null, instance, identity));
                    }
                }
            }
        }

        if (due.Count == 0)
        {
            return;
        }

        // OrderBy is stable in .NET, so ties keep the collection order above.
        foreach (DueTimer entry in due.OrderBy(entry => entry.Timer.AtMs).ToList())
        {
            DomainContext scheduled = context.ForScheduledWork(entry.Identity);
            beginning?.Invoke();
            if (entry.Instance is BehaviorInstanceState instance)
            {
                RunBehaviorTimer(scheduled, all, instance, entry.Timer);
                continue;
            }

            ModuleScriptsLoaded module = entry.Module!;
            ScriptTimer timer = entry.Timer;

            // Live liveness check: skip if an earlier callback in this step cancelled or replaced this timer.
            if (!entry.ModuleState!.Timers.Remove(timer))
            {
                continue;
            }

            if (module.Timers.Contains(timer.Name))
            {
                scheduled.Emit(new ScriptTimerFact(module.Id, timer.Name, timer.AtMs, timer.Tag));
                Call(scheduled, module, $"timer {timer.Name}", handlers => handlers.Timers[timer.Name], (engine, handler, scriptState) =>
                {
                    JsValue[] args = timer.Payload is JsonElement p
                        ? [scriptState, ScriptSchema.ToScript(engine, p)]
                        : [scriptState];
                    engine.Call(handler, JsValue.Undefined, args);
                });
            }
        }
    }

    private static string TimerIdentity(string owner, string module, ScriptTimer timer, int ordinal) =>
        FormattableString.Invariant($"tales.timer.{owner.Length}:{owner}.{module.Length}:{module}.{timer.Name.Length}:{timer.Name}.{timer.AtMs}.{ordinal}");

    private sealed record DueTimer(ScriptTimer Timer, ModuleScriptsLoaded? Module, ModuleScriptState? ModuleState, BehaviorInstanceState? Instance, string Identity);

    /// <summary>
    /// Fires one behavior instance timer, unless an earlier callback this step removed it, or its owner is gone
    /// or no longer carries the behavior (then the instance is dropped with its other timers, so a destroyed
    /// barrel never fires its fuse). <c>timers.&lt;name&gt;(self, payload?)</c> gets the instance's <c>self</c>.
    /// </summary>
    private void RunBehaviorTimer(DomainContext context, ScriptState all, BehaviorInstanceState instance, ScriptTimer timer)
    {
        string ownerKey = instance.Owner;
        if (all.FindInstance(ownerKey, instance.Behavior) != instance || !instance.Timers.Contains(timer))
        {
            return;
        }

        (_, string ownerId, BehaviorOwner? ownerKind) = OwnerOf(ownerKey);
        BehaviorOwnerView? view = ownerKind?.Find(context, ownerId);
        BehaviorAttachment? attachment = view?.Attachments.FirstOrDefault(candidate => candidate.Behavior == instance.Behavior);
        if (view is null || attachment is null)
        {
            all.RemoveInstance(instance);
            context.Emit(new BehaviorOwnerFact("clear", ownerKey, null, 1, instance.Timers.Count));
            return;
        }

        instance.Timers.Remove(timer);
        if (LoadedBehaviorOf(instance.Behavior, out ModuleScriptsLoaded? module) is not LoadedBehavior behavior
            || module is null
            || !behavior.Timers.Contains(timer.Name))
        {
            return;
        }

        context.Emit(new BehaviorTimerFact("fire", behavior.QualifiedId, ownerKey, timer.Name, timer.AtMs, timer.Tag));
        ObjectInstance? self = null;
        string localName = behavior.Declared.Name;
        Call(context, module, $"behavior {behavior.QualifiedId} on {ownerKey} (timer {timer.Name})", handlers => handlers.Behaviors[localName].Timers[timer.Name], (engine, handler, _) =>
        {
            JsValue[] args = timer.Payload is JsonElement p
                ? [self!, ScriptSchema.ToScript(engine, p)]
                : [self!];
            engine.Call(handler, JsValue.Undefined, args);
            return true;
        }, prepare: (engine, effects, callContext, effectContext) =>
            self = Self(engine, callContext, effectContext, effects, behavior, ownerKey, view, attachment, null));
    }

    /// <summary>The value of <paramref name="module"/>'s state field <paramref name="field"/>: what its scripts last set (when it still conforms to the declared schema), else its declared start.</summary>
    public static JsonElement Field(DomainContext context, ModuleScriptsLoaded module, string field)
    {
        ModuleScriptState state = context.State.Get(ScriptsSection.Instance).Of(module.Id);
        ScriptStateField declared = module.Declared.State.First(entry => entry.Name == field);
        if (state.Fields.TryGetValue(field, out JsonElement value))
        {
            bool invalid = false;
            JsonElement? normalized = ScriptSchema.NormalizeJson(value, declared.Type, field, (_, _) => invalid = true);
            if (!invalid && normalized is JsonElement ok)
            {
                return ok;
            }
        }

        return declared.Default;
    }

    /// <param name="readOnly">For a query hook, why the call may only read: the effect functions and roll() refuse.</param>
    private void Call(DomainContext context, ModuleScriptsLoaded module, string call, Func<Handlers, JsValue> handlerOf, Action<Engine, JsValue, JsValue> invoke, string? readOnly = null)
    {
        Call(context, module, call, handlerOf, (engine, handler, state) =>
        {
            invoke(engine, handler, state);
            return true;
        }, readOnly);
    }

    /// <param name="prepare">For a behavior call, builds its <c>self</c> in the call's engine, given the call's effects, the context it reads and the context its effects report to.</param>
    private bool Call(DomainContext context, ModuleScriptsLoaded module, string call, Func<Handlers, JsValue> handlerOf, Func<Engine, JsValue, JsValue, bool> invoke, string? readOnly = null, string? zeroCostReason = null, string? noDiceReason = null, Action<Engine, List<Func<DomainContext, bool>>, DomainContext, DomainContext>? prepare = null)
    {
        List<PlayFact> readFacts = [];
        DomainContext readContext = context.DetachedReadOnly(readFacts);
        DomainContext callContext = readOnly is not null
            ? readContext
            : (zeroCostReason is not null || noDiceReason is not null ? context.WithoutDice() : context);
        DomainContext commitContext = zeroCostReason is not null ? callContext : context;
        List<Func<DomainContext, bool>> effects = [];
        List<(string EventKey, JsonElement Payload)> postCommitEvents = [];
        bool commit;
        try
        {
            HostInstallPolicy policy = readOnly is not null
                ? HostInstallPolicy.ReadOnly(readOnly)
                : zeroCostReason is not null
                    ? HostInstallPolicy.ZeroCost(zeroCostReason)
                    : noDiceReason is not null
                        ? HostInstallPolicy.NoDice(noDiceReason)
                        : HostInstallPolicy.Full;
            commit = WithRuntime(
                module,
                policy,
                callContext,
                effects,
                postCommitEvents,
                (engine, handlers) =>
                {
                    prepare?.Invoke(engine, effects, callContext, commitContext);
                    return invoke(engine, handlerOf(handlers), State(engine, callContext, module));
                },
                readContext: readContext,
                commitContext: commitContext);
        }
        catch (Exception error) when (ScriptProgram.Describe(error) is string reason)
        {
            context.Emit(new ScriptFailedFact(module.Id, call, reason));
            return false;
        }

        if (!commit)
        {
            return false;
        }

        if (readOnly is null)
        {
            foreach (PlayFact fact in readFacts)
            {
                context.Emit(fact);
            }
        }

        return RunEffects(commitContext, module.Id, effects, postCommitEvents);
    }

    private bool RunEffects(
        DomainContext commitContext,
        string moduleId,
        IReadOnlyList<Func<DomainContext, bool>> effects,
        IReadOnlyList<(string EventKey, JsonElement Payload)> postCommitEvents)
    {
        if (commitContext.IsPageWaitPaused)
        {
            if (effects.Count > 0 || postCommitEvents.Count > 0)
            {
                List<Func<DomainContext, bool>> deferredEffects = effects.ToList();
                List<(string EventKey, JsonElement Payload)> deferredEvents = postCommitEvents.ToList();
                commitContext.DeferAfterPageWait(next => RunEffects(next, moduleId, deferredEffects, deferredEvents));
            }

            return false;
        }

        bool mutated = false;
        for (int i = 0; i < effects.Count; i++)
        {
            mutated |= effects[i](commitContext);
            if (commitContext.IsPageWaitPaused)
            {
                if (i + 1 < effects.Count || postCommitEvents.Count > 0)
                {
                    List<Func<DomainContext, bool>> remainingEffects = effects.Skip(i + 1).ToList();
                    List<(string EventKey, JsonElement Payload)> remainingEvents = postCommitEvents.ToList();
                    commitContext.DeferAfterPageWait(next => RunEffects(next, moduleId, remainingEffects, remainingEvents));
                }

                return mutated;
            }
        }

        for (int i = 0; i < postCommitEvents.Count; i++)
        {
            (string eventKey, JsonElement payload) = postCommitEvents[i];
            mutated |= DispatchExportedEvent(commitContext, moduleId, eventKey, payload);
            if (commitContext.IsPageWaitPaused && i + 1 < postCommitEvents.Count)
            {
                List<(string EventKey, JsonElement Payload)> remainingEvents = postCommitEvents.Skip(i + 1).ToList();
                commitContext.DeferAfterPageWait(next => RunEffects(next, moduleId, [], remainingEvents));
                return mutated;
            }
        }

        return mutated;
    }

    /// <summary>Total pooled Jint runtime creations vs reuses across calls (diagnostics for tests).</summary>
    public int PooledRuntimeCreates { get; private set; }

    public int PooledRuntimeReuses { get; private set; }

    private T WithRuntime<T>(
        ModuleScriptsLoaded module,
        HostInstallPolicy policy,
        DomainContext context,
        List<Func<DomainContext, bool>> effects,
        List<(string EventKey, JsonElement Payload)> postCommitEvents,
        Func<Engine, Handlers, T> body,
        Action? onExternalRead = null,
        DomainContext? readContext = null,
        DomainContext? commitContext = null,
        Action<ModuleScriptsLoaded>? onQuery = null)
    {
        if (!module.Program.IsPureTopLevel)
        {
            Engine fresh = ScriptProgram.Open();
            Handlers freshHandlers = Handlers.Install(fresh);
            ScriptCallFrame freshFrame = new();
            freshFrame.Bind(policy, context, module, effects, postCommitEvents, onExternalRead, readContext, commitContext, onQuery);
            InstallHost(fresh, freshFrame, _registry, this, module, pooled: false);
            module.Program.Run(fresh);
            return body(fresh, freshHandlers);
        }

        if (module.RuntimePool.TryPop(out PooledScriptRuntime? pooled))
        {
            PooledRuntimeReuses++;
        }
        else
        {
            PooledRuntimeCreates++;
            Engine engine = ScriptProgram.Open();
            Handlers handlers = Handlers.Install(engine);
            ScriptCallFrame frame = new();
            InstallHost(engine, frame, _registry, this, module, pooled: true);
            module.Program.Run(engine);
            handlers.Seal(engine);
            ScriptProgram.FreezeForReuse(engine, module.Program.PureConstNames);
            pooled = new PooledScriptRuntime(engine, handlers, frame);
        }

        bool reusable = true;
        try
        {
            pooled.Frame.Bind(policy, context, module, effects, postCommitEvents, onExternalRead, readContext, commitContext, onQuery);
            pooled.Engine.Constraints.Reset();
            return body(pooled.Engine, pooled.Handlers);
        }
        catch (Exception error)
        {
            if (ScriptProgram.Describe(error) is null)
            {
                reusable = false;
            }

            throw;
        }
        finally
        {
            pooled.Frame.Clear();
            if (reusable)
            {
                module.RuntimePool.Push(pooled);
            }
        }
    }

    private static void InstallHost(
        Engine engine,
        ScriptCallFrame frame,
        DomainRegistry registry,
        ScriptSet? owner,
        ModuleScriptsLoaded? module,
        bool pooled)
    {
        ScriptHostInstaller host = new(engine, () => frame.Policy);
        host.Install("set", 2, ScriptFuncKind.StateWrite, args =>
        {
            string field = Text(args, 0, "set's field");
            ScriptStateField? declared = module!.Declared.State.FirstOrDefault(entry => entry.Name == field);
            if (declared is null)
            {
                throw new ScriptValueException($"set(\"{field}\", ...) names no state field of {module.Id}; its fields are {Names(module.Declared.State.Select(entry => entry.Name))}");
            }

            JsonElement normalized = ScriptSchema.FromScript(Arg(args, 1), declared.Type, $"state field {field}");
            ModuleScriptState activeState = frame.ModuleState!;
            frame.Effects!.Add(active =>
            {
                activeState.Fields[field] = normalized;
                active.Emit(new ScriptStateFact(module.Id, field, normalized));
                return true;
            });
            return JsValue.Undefined;
        });
        host.Install("after", 2, ScriptFuncKind.WorldEffect, args =>
        {
            double ms = Arg(args, 0).IsNumber() ? Arg(args, 0).AsNumber() : -1;
            string name = Text(args, 1, "after's timer");
            if (ms < 1 || ms != Math.Floor(ms) || ms > int.MaxValue)
            {
                throw new ScriptValueException($"after(ms, \"{name}\") takes a whole number of milliseconds, 1 or more, but the script gave {Arg(args, 0)}");
            }

            if (!module!.Timers.Contains(name))
            {
                throw new ScriptValueException($"after(ms, \"{name}\") names no timer of {module.Id}; its timers are {Names(module.Timers.Order(StringComparer.Ordinal))}");
            }

            (string? tag, JsonElement? payload) = TimerOptions(Arg(args, 2), "after", name);

            long at = frame.Context!.NowMs + (long)ms;
            ModuleScriptState activeState = frame.ModuleState!;
            frame.Effects!.Add(active =>
            {
                if (tag is not null)
                {
                    activeState.Timers.RemoveAll(existing => string.Equals(existing.Tag, tag, StringComparison.Ordinal));
                }

                activeState.Timers.Add(new ScriptTimer(at, name, tag, payload));
                active.Emit(new ScriptTimerSetFact(module.Id, name, at, tag));
                return true;
            });
            return JsValue.Undefined;
        });
        host.Install("cancel_timer", 1, ScriptFuncKind.WorldEffect, args =>
        {
            string tag = Text(args, 0, "cancel_timer's tag");
            if (string.IsNullOrWhiteSpace(tag))
            {
                throw new ScriptValueException("cancel_timer(tag) requires a non-empty string tag");
            }

            ModuleScriptState activeState = frame.ModuleState!;
            frame.Effects!.Add(active =>
            {
                int removed = activeState.Timers.RemoveAll(existing => string.Equals(existing.Tag, tag, StringComparison.Ordinal));
                if (removed > 0)
                {
                    active.Emit(new ScriptTimerCancelledFact(module!.Id, tag, removed));
                    return true;
                }

                return false;
            });
            return JsValue.Undefined;
        });
        host.Install("say", 1, ScriptFuncKind.Output, args =>
        {
            string text = Text(args, 0, "say's text");
            frame.Effects!.Add(active =>
            {
                active.Emit(new ScriptSaidFact(module!.Id, text));
                return false;
            });
            return JsValue.Undefined;
        });
        host.Install("op", 1, ScriptFuncKind.WorldEffect, args =>
        {
            (ScriptOperation registered, JsonElement fields) = owner!.Operation(Arg(args, 0));
            frame.Effects!.Add(active => active.TryDeferScriptOperation?.Invoke(module!.Id, registered.Shape.Name, fields) == true
                || ApplyOperation(active, module!.Id, registered, fields) is null);
            return JsValue.Undefined;
        }, allowInWake: false);
        host.Install("emitEvent", 1, ScriptFuncKind.WorldEffect, args =>
        {
            string name = Text(args, 0, "emitEvent's event name");
            ScriptExportEvent? decl = module!.Declared.ExportsOrEmpty.Events.FirstOrDefault(ev => ev.Name == name);
            if (decl is null)
            {
                throw new ScriptValueException($"emitEvent(\"{name}\", ...) names no exported event declared by '{module.Id}'; events: {Names(module.Declared.ExportsOrEmpty.Events.Select(ev => ev.Name))}");
            }

            JsValue rawPayload = Arg(args, 1);
            JsonElement normalized = NormalizeOptionalSchemaArg(engine, rawPayload, decl.Payload, $"emitEvent(\"{name}\") payload");
            frame.PostCommitEvents!.Add(($"{module.Id}:{name}", normalized));
            return JsValue.Undefined;
        });
        host.Install("query", 1, ScriptFuncKind.Read, args =>
        {
            string qualified = Text(args, 0, "query's name");
            (ModuleScriptsLoaded targetModule, string queryName) = owner!.ResolveExportTarget(module!, qualified, "query");

            // A view (onQuery) keys its cache on the queried module's state; anywhere else that reads
            // for a view, such as a query inside a query, makes the view uncacheable.
            if (frame.OnQuery is not null)
            {
                frame.OnQuery(targetModule);
            }
            else
            {
                frame.OnExternalRead?.Invoke();
            }

            ScriptExportQuery? decl = targetModule.Declared.ExportsOrEmpty.Queries.FirstOrDefault(q => q.Name == queryName);
            if (decl is null || !targetModule.ExportedQueries.Contains(queryName))
            {
                throw new ScriptValueException($"query(\"{qualified}\", ...) names no exported query of '{targetModule.Id}'; queries: {Names(targetModule.Declared.ExportsOrEmpty.Queries.Select(q => q.Name))}");
            }

            JsonElement normalizedArgs = NormalizeOptionalSchemaArg(engine, Arg(args, 1), decl.Params, $"query(\"{qualified}\") args");
            JsonElement result = owner.RunExportedQuery(frame.ProjectionContext!, targetModule, decl, qualified, normalizedArgs, frame.OnExternalRead);
            return ScriptSchema.ToScript(engine, result);
        });
        host.Install("action", 1, ScriptFuncKind.WorldEffect, args =>
        {
            (ModuleScriptsLoaded targetModule, ScriptExportAction decl, string qualified) = owner!.ExportedAction(module!, Arg(args, 0));
            JsonElement normalizedArgs = NormalizeOptionalSchemaArg(engine, Arg(args, 1), decl.Params, $"action(\"{qualified}\") args");
            frame.Effects!.Add(active => owner.RunExportedAction(active, module!.Id, targetModule, decl, qualified, normalizedArgs));
            return JsValue.Undefined;
        }, allowInWake: false);
        InstallGroups(host, owner, frame, module);
        host.Install("def", 2, ScriptFuncKind.Read, args =>
        {
            string type = Text(args, 0, "def's type");
            if (string.Equals(type, "area", StringComparison.Ordinal))
            {
                frame.OnExternalRead?.Invoke();
            }

            string id = Text(args, 1, "def's id");
            int colon = id.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || colon == id.Length - 1)
            {
                throw new ScriptValueException($"def(\"{type}\", \"{id}\") expects a qualified definition ID \"module:id\"");
            }

            string targetMod = id[..colon];
            if (!module!.VisibleModules.Contains(targetMod))
            {
                throw new ScriptValueException($"def(\"{type}\", \"{id}\") refers to module '{targetMod}', which '{module.Id}' does not directly require");
            }

            IDefinition? found = frame.Context!.Definitions.Find(type, id);
            return found is null ? JsValue.Null : DefinitionToScript(engine, frame.Context.Definitions, found);
        });
        host.Install("defs", 1, ScriptFuncKind.Read, args =>
        {
            string type = Text(args, 0, "defs's type");
            if (string.Equals(type, "area", StringComparison.Ordinal))
            {
                frame.OnExternalRead?.Invoke();
            }

            JsValue[] items = frame.Context!.Definitions.OfType(type)
                .Where(definition => module!.VisibleModules.Contains(definition.Module))
                .Select(definition => DefinitionToScript(engine, frame.Context.Definitions, definition))
                .ToArray();
            JsArray list = new(engine, items);
            Freeze(engine, list);
            return list;
        });
        host.Install("roll", 1, ScriptFuncKind.Dice, args =>
        {
            double sides = Arg(args, 0).IsNumber() ? Arg(args, 0).AsNumber() : 0;
            if (sides < 1 || sides != Math.Floor(sides) || sides > int.MaxValue)
            {
                throw new ScriptValueException($"roll(sides) takes a whole number of sides, 1 or more, but the script gave {Arg(args, 0)}");
            }

            if (frame.Context!.DiceOrNull is null)
            {
                throw new ScriptValueException("roll() can't run here: no dice are available in a read-only or zero-cost context");
            }

            return JsNumber.Create(frame.Context.DiceOrNull.Roll(1, (int)sides));
        });
        host.Install("read", 1, ScriptFuncKind.Read, args =>
        {
            frame.OnExternalRead?.Invoke();
            string path = Text(args, 0, "read's path");
            int dot = path.IndexOf('.', StringComparison.Ordinal);
            ScriptRoot? root = dot > 0 ? registry.ScriptRoots.FirstOrDefault(candidate => candidate.Name == path[..dot]) : null;
            Value? value = root?.Read(frame.Context!, path[(dot + 1)..]);
            return value is Value found
                ? ScriptValues.ToScript(found)
                : throw new ScriptValueException($"read(\"{path}\") names nothing; roots: {Names(registry.ScriptRoots.Select(candidate => candidate.Name + ".*"))}");
        });
        host.Install("slice", 1, ScriptFuncKind.Read, args =>
        {
            frame.OnExternalRead?.Invoke();
            string key = Text(args, 0, "slice's key");
            if (owner!._viewDepth > 0 && string.Equals(key, "views", StringComparison.Ordinal))
            {
                throw new ScriptValueException("slice(\"views\") cannot run inside a project() view or a query called by one");
            }

            ProjectionSlice? registered = registry.Slices.FirstOrDefault(candidate => candidate.Key == key);
            if (registered is null)
            {
                throw new ScriptValueException($"slice(\"{key}\") names no registered projection slice; slices: {Names(registry.Slices.Select(candidate => candidate.Key))}");
            }

            return JsonNodeToScript(engine, registered.Project(frame.ProjectionContext!));
        }, allowInView: false);
        CharacterHandles? installedHandles = CharacterHandles.Install(host, frame.Context, frame.EffectContext, module, registry, frame.Effects, frame.OnExternalRead, pooled: pooled);
        if (installedHandles is not null)
        {
            frame.Handles = installedHandles;
            EngineHandles.AddOrUpdate(engine, installedHandles);
        }

        foreach (ScriptFunction function in registry.ScriptFunctions)
        {
            host.Install(function.Name, function.Parameters.Count, ScriptFuncKind.Read, args =>
            {
                List<Value> values = [];
                for (int index = 0; index < function.Parameters.Count; index++)
                {
                    values.Add(ScriptValues.FromScript(Arg(args, index), function.Parameters[index], $"{function.Name}'s argument {index + 1}"));
                }

                return ScriptValues.ToScript(function.Call(values));
            });
        }

        foreach (ScriptQuery query in registry.ScriptQueries)
        {
            int requiredCount = Math.Max(0, query.Parameters.Count - query.OptionalCount);
            host.Install(query.Name, requiredCount, ScriptFuncKind.Read, args =>
            {
                frame.OnExternalRead?.Invoke();
                List<Value> values = [];
                for (int index = 0; index < query.Parameters.Count; index++)
                {
                    JsValue raw = Arg(args, index);
                    if (index >= requiredCount && (raw.IsUndefined() || raw.IsNull()))
                    {
                        break;
                    }

                    if (query.AnyScalarParameters is not null && query.AnyScalarParameters.Contains(index))
                    {
                        Value? scalar = ScriptValues.FromAny(raw);
                        if (scalar is null)
                        {
                            throw new ScriptValueException($"{query.Name}'s argument {query.Parameters[index].Name} must be a string, number, or boolean");
                        }

                        values.Add(scalar.Value);
                    }
                    else
                    {
                        values.Add(ScriptValues.FromScript(raw, query.Parameters[index].Type, $"{query.Name}'s argument {query.Parameters[index].Name}"));
                    }
                }

                return ToScript(engine, query.Call(frame.Context!, values));
            });
        }

        foreach (IGrouping<string, ScriptNamespaceQuery> group in registry.ScriptNamespaceQueries.GroupBy(query => query.Namespace))
        {
            JsObject? space = group.Key.Length == 0 ? null : new JsObject(engine);
            foreach (ScriptNamespaceQuery query in group)
            {
                int requiredCount = Math.Max(0, query.Parameters.Count - query.OptionalCount);
                host.InstallNamespaceQuery(query, space, requiredCount, args =>
                {
                    frame.OnExternalRead?.Invoke();
                    List<JsonElement> values = [];
                    for (int index = 0; index < query.Parameters.Count; index++)
                    {
                        ScriptRecordField parameter = query.Parameters[index];
                        JsValue raw = Arg(args, index);
                        if (index >= requiredCount && (raw.IsUndefined() || raw.IsNull()))
                        {
                            values.Add(ScriptSchema.NullElement);
                            continue;
                        }

                        values.Add(ScriptSchema.FromScript(raw, parameter.Type, $"{query.QualifiedName}'s argument {parameter.Name}"));
                    }

                    return ToScript(engine, query.Call(frame.Context!, values));
                });
            }

            if (space is not null)
            {
                space.PreventExtensions();
                Freeze(engine, space);
                engine.SetValue(group.Key, space);
            }
        }
    }

    /// <summary>Reads <c>after(ms, name, { payload?, tag? })</c>'s options.</summary>
    private static (string? Tag, JsonElement? Payload) TimerOptions(JsValue optionsVal, string call, string name)
    {
        string? tag = null;
        JsonElement? payload = null;
        if (optionsVal.IsUndefined() || optionsVal.IsNull())
        {
            return (tag, payload);
        }

        if (!optionsVal.IsObject() || optionsVal.IsArray() || optionsVal.IsCallable())
        {
            throw new ScriptValueException($"{call}(ms, \"{name}\", options) expects an options object {{ payload?, tag? }}");
        }

        ObjectInstance optObj = optionsVal.AsObject();
        foreach (JsValue key in optObj.GetOwnPropertyKeys(Types.String))
        {
            if (!optObj.GetOwnProperty(key).Enumerable)
            {
                continue;
            }

            string propName = key.AsString();
            JsValue propVal = optObj.Get(propName);
            if (propVal.IsUndefined())
            {
                continue;
            }

            if (propName == "tag")
            {
                if (!propVal.IsString() || string.IsNullOrWhiteSpace(propVal.AsString()))
                {
                    throw new ScriptValueException($"{call}(ms, \"{name}\", {{ tag }}) requires a non-empty string tag");
                }

                tag = propVal.AsString();
            }
            else if (propName == "payload")
            {
                payload = ScriptSchema.FromScriptUntyped(propVal, $"{call}(\"{name}\") payload");
            }
            else
            {
                throw new ScriptValueException($"{call}(ms, \"{name}\", options) has unknown option '{propName}'; allowed options: payload, tag");
            }
        }

        return (tag, payload);
    }

    /// <summary>
    /// The <c>self</c> a behavior handler gets: its qualified ID, its owner (as the owning domain
    /// describes it), its attachment's config, its instance state (declared starts for fields it
    /// never set) and the instance-scoped <c>set</c>, <c>after</c> and <c>cancel_timer</c>, whose
    /// timer tags never reach another owner's instance. <paramref name="readOnly"/> refuses those three.
    /// </summary>
    private static ObjectInstance Self(
        Engine engine,
        DomainContext context,
        DomainContext effectContext,
        List<Func<DomainContext, bool>> effects,
        LoadedBehavior behavior,
        string owner,
        BehaviorOwnerView view,
        BehaviorAttachment attachment,
        string? readOnly)
    {
        ScriptState all = context.State.Get(ScriptsSection.Instance);
        BehaviorInstanceState? existing = all.FindInstance(owner, behavior.QualifiedId);

        // Effects commit to this very instance, wherever its owner is keyed when they run: an operation
        // earlier in the handler that carries the owner elsewhere takes the instance along, and one that
        // removes the owner (or replaces it with a new object of the same ID) drops the effects.
        BehaviorInstanceState? bound = readOnly is null ? existing ?? all.InstanceOf(owner, behavior.QualifiedId) : existing;
        string label = behavior.QualifiedId;
        JsObject self = new(engine);
        self.Set("behavior", behavior.QualifiedId);
        self.Set("owner", ScriptSchema.ToScript(engine, view.Info));
        self.Set("config", ScriptSchema.ToScript(engine, attachment.Config));
        JsObject state = new(engine);
        foreach (ScriptStateField field in behavior.Declared.State)
        {
            state.Set(field.Name, ScriptSchema.ToScript(engine, InstanceField(existing, field)));
        }

        state.PreventExtensions();
        Freeze(engine, state);
        self.Set("state", state);

        JsValue Refuse(string name) => throw new ScriptValueException($"self.{name}() can't run here: {readOnly}, which may only read");

        self.Set("set", new ClrFunction(engine, "set", (_, args) =>
        {
            if (readOnly is not null)
            {
                return Refuse("set");
            }

            string field = Text(args, 0, "self.set's field");
            ScriptStateField declared = behavior.Declared.State.FirstOrDefault(entry => entry.Name == field)
                ?? throw new ScriptValueException($"self.set(\"{field}\", ...) names no state field of behavior {label}; its fields are {Names(behavior.Declared.State.Select(entry => entry.Name))}");
            JsonElement normalized = ScriptSchema.FromScript(Arg(args, 1), declared.Type, $"{label} state field {field}");
            effects.Add(active =>
            {
                if (!all.IsLive(bound!))
                {
                    return false;
                }

                bound!.Fields[field] = normalized;
                active.Emit(new BehaviorStateFact(behavior.QualifiedId, bound.Owner, field, normalized));
                return true;
            });
            return JsValue.Undefined;
        }, 2));
        self.Set("after", new ClrFunction(engine, "after", (_, args) =>
        {
            if (readOnly is not null)
            {
                return Refuse("after");
            }

            double ms = Arg(args, 0).IsNumber() ? Arg(args, 0).AsNumber() : -1;
            string name = Text(args, 1, "self.after's timer");
            if (ms < 1 || ms != Math.Floor(ms) || ms > int.MaxValue)
            {
                throw new ScriptValueException($"self.after(ms, \"{name}\") takes a whole number of milliseconds, 1 or more, but the script gave {Arg(args, 0)}");
            }

            if (!behavior.Timers.Contains(name))
            {
                throw new ScriptValueException($"self.after(ms, \"{name}\") names no timer of behavior {label}; its timers are {Names(behavior.Timers.Order(StringComparer.Ordinal))}");
            }

            (string? tag, JsonElement? payload) = TimerOptions(Arg(args, 2), "self.after", name);
            long at = context.NowMs + (long)ms;
            effects.Add(active =>
            {
                if (!all.IsLive(bound!))
                {
                    return false;
                }

                if (tag is not null)
                {
                    bound!.Timers.RemoveAll(timer => string.Equals(timer.Tag, tag, StringComparison.Ordinal));
                }

                bound!.Timers.Add(new ScriptTimer(at, name, tag, payload));
                active.Emit(new BehaviorTimerFact("set", behavior.QualifiedId, bound.Owner, name, at, tag));
                return true;
            });
            return JsValue.Undefined;
        }, 2));
        self.Set("cancel_timer", new ClrFunction(engine, "cancel_timer", (_, args) =>
        {
            if (readOnly is not null)
            {
                return Refuse("cancel_timer");
            }

            string tag = Text(args, 0, "self.cancel_timer's tag");
            if (string.IsNullOrWhiteSpace(tag))
            {
                throw new ScriptValueException("self.cancel_timer(tag) requires a non-empty string tag");
            }

            effects.Add(active =>
            {
                if (bound is null || !all.IsLive(bound))
                {
                    return false;
                }

                int removed = bound.Timers.RemoveAll(timer => string.Equals(timer.Tag, tag, StringComparison.Ordinal));
                if (removed == 0)
                {
                    return false;
                }

                active.Emit(new BehaviorTimerFact("cancel", behavior.QualifiedId, bound.Owner, null, active.NowMs, tag, removed));
                return true;
            });
            return JsValue.Undefined;
        }, 1));
        self.PreventExtensions();
        Freeze(engine, self);
        return self;
    }

    /// <summary>An instance's state field: what its scripts last set (when it still conforms), else the declared start.</summary>
    private static JsonElement InstanceField(BehaviorInstanceState? instance, ScriptStateField declared)
    {
        if (instance is not null && instance.Fields.TryGetValue(declared.Name, out JsonElement value))
        {
            bool invalid = false;
            JsonElement? normalized = ScriptSchema.NormalizeJson(value, declared.Type, declared.Name, (_, _) => invalid = true);
            if (!invalid && normalized is JsonElement ok)
            {
                return ok;
            }
        }

        return declared.Default;
    }

    private (string Kind, string Id, BehaviorOwner? Owner) OwnerOf(string ownerKey)
    {
        (string kind, string id) = BehaviorOwner.Split(ownerKey);
        return (kind, id, _registry.BehaviorOwners.FirstOrDefault(owner => owner.Kind == kind));
    }

    private LoadedBehavior? LoadedBehaviorOf(string qualifiedId, out ModuleScriptsLoaded? module)
    {
        module = null;
        int colon = qualifiedId.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0 || !_byId.TryGetValue(qualifiedId[..colon], out ModuleScriptsLoaded? found))
        {
            return null;
        }

        module = found;
        return found.Behaviors.TryGetValue(qualifiedId[(colon + 1)..], out LoadedBehavior? behavior) ? behavior : null;
    }

    /// <summary>Runs <c>start(self)</c> of each behavior attached to the new owner <paramref name="ownerKey"/>, in attachment order.</summary>
    public void StartBehaviors(DomainContext context, string ownerKey)
    {
        (_, string ownerId, BehaviorOwner? ownerKind) = OwnerOf(ownerKey);
        if (ownerKind?.Find(context, ownerId) is not BehaviorOwnerView view)
        {
            return;
        }

        foreach (BehaviorAttachment attachment in view.Attachments)
        {
            if (LoadedBehaviorOf(attachment.Behavior, out ModuleScriptsLoaded? module) is not LoadedBehavior { HasStart: true } behavior || module is null)
            {
                continue;
            }

            ObjectInstance? self = null;
            string localName = behavior.Declared.Name;
            Call(context, module, $"behavior {behavior.QualifiedId} on {ownerKey} (start)", handlers => handlers.Behaviors[localName].Start!, (engine, handler, _) =>
            {
                engine.Call(handler, JsValue.Undefined, [self!]);
                return true;
            }, prepare: (engine, effects, callContext, effectContext) =>
                self = Self(engine, callContext, effectContext, effects, behavior, ownerKey, view, attachment, null));
        }
    }

    /// <summary>
    /// Dispatches a verb aimed at <paramref name="ownerKey"/> straight to the behaviors attached to that
    /// owner, in attachment order, instead of through module-wide hooks, so unrelated behavior modules
    /// never contend: each behavior with a <c>verb</c> handler gets <c>decide(query, self)</c> (read-only,
    /// dice-free) returning <c>"pass"</c>, <c>"take"</c> or <c>{ kind: "refuse", reason }</c>; the first
    /// to take runs <c>run(query, self)</c>, which may return a text refusing it. Returns true when a
    /// behavior took or refused the verb; false when every behavior passed (or none is attached).
    /// </summary>
    public bool DispatchBehaviorVerb(DomainContext context, string ownerKey, IReadOnlyList<(string Name, ScriptArg Value)> query)
    {
        (_, string ownerId, BehaviorOwner? ownerKind) = OwnerOf(ownerKey);
        if (ownerKind?.Find(context, ownerId) is not BehaviorOwnerView view || view.Attachments.Count == 0)
        {
            return false;
        }

        string verb = query.FirstOrDefault(field => field.Name == "verb").Value.One is Value verbValue && verbValue.Type == ExprType.Text ? verbValue.Text : "";
        List<(BehaviorAttachment Attachment, LoadedBehavior Behavior, ModuleScriptsLoaded Module)> chain = [];
        foreach (BehaviorAttachment attachment in view.Attachments)
        {
            if (LoadedBehaviorOf(attachment.Behavior, out ModuleScriptsLoaded? module) is LoadedBehavior behavior && behavior.HasVerb && module is not null)
            {
                chain.Add((attachment, behavior, module));
            }
        }

        ObjectInstance? decideSelf = null;
        ObjectInstance? runSelf = null;
        ScriptState? activeAll = null;
        bool activeFresh = false;
        BehaviorInstanceState? activeInstance = null;
        return TryRunDecideThenRun(
            context,
            chain,
            entry => entry.Module,
            entry => $"behavior {entry.Behavior.QualifiedId} on {ownerKey} (decide {verb})",
            entry => $"behavior {entry.Behavior.QualifiedId} on {ownerKey} (run {verb})",
            entry => $"behavior {entry.Behavior.QualifiedId}'s verb decide phase is read-only",
            entry => $"behavior {entry.Behavior.QualifiedId} verb",
            "extendCommand",
            entry => $"behavior {entry.Behavior.QualifiedId}'s verb run handler",
            (entry, handlers) => handlers.Behaviors[entry.Behavior.Declared.Name].Verb!.Decide,
            (entry, handlers) => handlers.Behaviors[entry.Behavior.Declared.Name].Verb!.Run,
            (_, engine, _) => [Fields(engine, query), decideSelf!],
            (_, engine, _) => [Fields(engine, query), runSelf!],
            out _,
            prepareDecide: entry => (engine, effects, readContext, effectContext) =>
                decideSelf = Self(engine, readContext, effectContext, effects, entry.Behavior, ownerKey, view, entry.Attachment, $"behavior {entry.Behavior.QualifiedId}'s verb decide phase is read-only"),
            prepareRun: entry => (engine, effects, readContext, effectContext) =>
                runSelf = Self(engine, readContext, effectContext, effects, entry.Behavior, ownerKey, view, entry.Attachment, null),
            beforeRun: entry =>
            {
                // The run phase binds its effects to the instance (made now when the owner has none yet; dropped
                // again below if the handler left it empty, so a verb that sets nothing keeps nothing).
                activeAll = context.State.Get(ScriptsSection.Instance);
                activeFresh = activeAll.FindInstance(ownerKey, entry.Behavior.QualifiedId) is null;
                activeInstance = activeAll.InstanceOf(ownerKey, entry.Behavior.QualifiedId);
            },
            afterRun: _ =>
            {
                if (activeFresh && activeInstance is not null && activeInstance.Fields.Count == 0 && activeInstance.Timers.Count == 0)
                {
                    activeAll!.RemoveInstance(activeInstance);
                }
            });
    }

    private (ModuleScriptsLoaded Target, string Member) ResolveExportTarget(ModuleScriptsLoaded caller, string qualified, string verb)
    {
        int colon = qualified.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0 || colon == qualified.Length - 1)
        {
            throw new ScriptValueException($"{verb}(\"{qualified}\", ...) expects a qualified name \"module:name\"");
        }

        string targetMod = qualified[..colon];
        string member = qualified[(colon + 1)..];
        if (!caller.VisibleModules.Contains(targetMod))
        {
            throw new ScriptValueException($"{verb}(\"{qualified}\", ...) refers to module '{targetMod}', which '{caller.Id}' does not directly require");
        }

        if (!_byId.TryGetValue(targetMod, out ModuleScriptsLoaded? targetModule))
        {
            throw new ScriptValueException($"{verb}(\"{qualified}\", ...) names module '{targetMod}', which has no loaded scripts");
        }

        return (targetModule, member);
    }

    private static JsonElement NormalizeOptionalSchemaArg(Engine engine, JsValue raw, ScriptSchemaType schema, string path)
    {
        if (raw.IsUndefined() && schema is ScriptRecordType record && record.Fields.All(f => f.Type.Nullable))
        {
            return ScriptSchema.FromScript(new JsObject(engine), schema, path);
        }

        return ScriptSchema.FromScript(raw, schema, path);
    }

    private static JsValue DefinitionToScript(Engine engine, IDefinitionLookup definitions, IDefinition definition)
    {
        JsObject obj = new(engine);
        foreach (JsonProperty property in definition.Json.EnumerateObject())
        {
            string childPath = $"$.{property.Name}";
            obj.DefineOwnProperty(property.Name, new PropertyDescriptor(DefinitionJsonToScript(engine, definitions, definition, property.Value, childPath), writable: true, enumerable: true, configurable: true));
        }

        obj.DefineOwnProperty("module", new PropertyDescriptor(new JsString(definition.Module), writable: true, enumerable: true, configurable: true));
        obj.DefineOwnProperty("qualified_id", new PropertyDescriptor(new JsString(definition.QualifiedId), writable: true, enumerable: true, configurable: true));
        Freeze(engine, obj);
        return obj;
    }

    private static JsValue DefinitionJsonToScript(Engine engine, IDefinitionLookup definitions, IDefinition definition, JsonElement value, string path)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return JsValue.Null;
            case JsonValueKind.True:
                return JsBoolean.True;
            case JsonValueKind.False:
                return JsBoolean.False;
            case JsonValueKind.Number:
                return JsNumber.Create(value.GetDouble());
            case JsonValueKind.String:
                if (definitions.TryReferenceValue(definition, path) is IDefinition resolved)
                {
                    return new JsString(resolved.QualifiedId);
                }

                return new JsString(value.GetString()!);
            case JsonValueKind.Array:
                {
                    int len = value.GetArrayLength();
                    JsValue[] items = new JsValue[len];
                    for (int i = 0; i < len; i++)
                    {
                        items[i] = DefinitionJsonToScript(engine, definitions, definition, value[i], $"{path}[{i}]");
                    }

                    JsArray array = new(engine, items);
                    Freeze(engine, array);
                    return array;
                }
            case JsonValueKind.Object:
                {
                    JsObject obj = new(engine);
                    foreach (JsonProperty property in value.EnumerateObject())
                    {
                        obj.DefineOwnProperty(property.Name, new PropertyDescriptor(DefinitionJsonToScript(engine, definitions, definition, property.Value, $"{path}.{property.Name}"), writable: true, enumerable: true, configurable: true));
                    }

                    Freeze(engine, obj);
                    return obj;
                }
            default:
                return JsValue.Null;
        }
    }

    private const int MaxOperationDepth = 32;

    private const int MaxOperationNodes = ScriptSchema.MaxNodes;

    /// <summary>
    /// An operation object as JSON, with every number passed through the same
    /// conversion as <c>set()</c> and hook answers (<see cref="ScriptValues.Number"/>):
    /// rounded to 6 places, and a call failure when it is not finite or out of
    /// range. A function, symbol, cycle or oversized/sparse array is a failure too;
    /// undefined fields are left out.
    /// </summary>
    private static string OperationJson(JsValue operation)
    {
        HashSet<ObjectInstance> visiting = new(ReferenceEqualityComparer.Instance);
        int nodes = 0;
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            WriteJson(writer, operation, "op", visiting, depth: 0, ref nodes);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteJson(Utf8JsonWriter writer, JsValue value, string path, HashSet<ObjectInstance> visiting, int depth, ref int nodes)
    {
        if (++nodes > MaxOperationNodes)
        {
            throw new ScriptValueException($"{path} exceeds the operation payload limit ({MaxOperationNodes} values)");
        }

        if (value.IsNull())
        {
            writer.WriteNullValue();
        }
        else if (value.IsBoolean())
        {
            writer.WriteBooleanValue(value.AsBoolean());
        }
        else if (value.IsString())
        {
            writer.WriteStringValue(value.AsString());
        }
        else if (value.IsNumber())
        {
            writer.WriteNumberValue(ScriptValues.Number(value.AsNumber(), path));
        }
        else if (value.IsArray())
        {
            if (depth >= MaxOperationDepth)
            {
                throw new ScriptValueException($"{path} is nested deeper than {MaxOperationDepth} levels");
            }

            ArrayInstance array = value.AsArray();
            if (!visiting.Add(array))
            {
                throw new ScriptValueException($"{path} contains a circular reference");
            }

            try
            {
                double rawLength = array.Get("length").AsNumber();
                if (!double.IsFinite(rawLength) || rawLength < 0 || rawLength > MaxOperationNodes || nodes + (long)rawLength > MaxOperationNodes)
                {
                    throw new ScriptValueException($"{path} array length ({rawLength}) exceeds the operation payload limit ({MaxOperationNodes} values)");
                }

                uint length = (uint)rawLength;
                writer.WriteStartArray();
                for (uint index = 0; index < length; index++)
                {
                    JsValue item = array.Get(index.ToString(CultureInfo.InvariantCulture));
                    WriteJson(writer, item.IsUndefined() ? JsValue.Null : item, $"{path}[{index}]", visiting, depth + 1, ref nodes);
                }

                writer.WriteEndArray();
            }
            finally
            {
                visiting.Remove(array);
            }
        }
        else if (value.IsObject() && !value.IsCallable())
        {
            if (depth >= MaxOperationDepth)
            {
                throw new ScriptValueException($"{path} is nested deeper than {MaxOperationDepth} levels");
            }

            ObjectInstance obj = value.AsObject();
            if (!visiting.Add(obj))
            {
                throw new ScriptValueException($"{path} contains a circular reference");
            }

            try
            {
                writer.WriteStartObject();
                foreach (JsValue key in obj.GetOwnPropertyKeys(Types.String))
                {
                    JsValue field = obj.Get(key);
                    if (!field.IsUndefined() && obj.GetOwnProperty(key).Enumerable)
                    {
                        writer.WritePropertyName(key.AsString());
                        WriteJson(writer, field, $"{path}.{key.AsString()}", visiting, depth + 1, ref nodes);
                    }
                }

                writer.WriteEndObject();
            }
            finally
            {
                visiting.Remove(obj);
            }
        }
        else
        {
            throw new ScriptValueException($"{path} must be a number, boolean, text, null, array or object, but the script gave {value.Type.ToString().ToLowerInvariant()}");
        }
    }

    private static JsValue State(Engine engine, DomainContext context, ModuleScriptsLoaded module)
    {
        JsObject state = new(engine);
        foreach (ScriptStateField field in module.Declared.State)
        {
            state.Set(field.Name, ScriptSchema.ToScript(engine, Field(context, module, field.Name)));
        }

        state.PreventExtensions();
        Freeze(engine, state);
        return state;
    }

    /// <summary>A frozen object of <paramref name="fields"/>: values, lists, records and lists of records, all frozen.</summary>
    private static JsValue Fields(Engine engine, IReadOnlyList<(string Name, ScriptArg Value)> fields)
    {
        JsObject result = new(engine);
        foreach ((string name, ScriptArg value) in fields)
        {
            result.Set(name, ToScript(engine, value));
        }

        Freeze(engine, result);
        return result;
    }

    /// <summary>Converts a projection slice's <see cref="System.Text.Json.Nodes.JsonNode"/> into a frozen Jint value safe for read-only script access.</summary>
    private static JsValue JsonNodeToScript(Engine engine, System.Text.Json.Nodes.JsonNode? node)
    {
        if (node is null)
        {
            return JsValue.Null;
        }

        if (node is System.Text.Json.Nodes.JsonValue value)
        {
            if (value.TryGetValue(out bool b))
            {
                return b ? JsBoolean.True : JsBoolean.False;
            }

            if (value.TryGetValue(out decimal dec))
            {
                return JsNumber.Create((double)dec);
            }

            if (value.TryGetValue(out double d))
            {
                return double.IsFinite(d) ? JsNumber.Create(d) : JsValue.Null;
            }

            if (value.TryGetValue(out long l))
            {
                return JsNumber.Create(l);
            }

            if (value.TryGetValue(out int i))
            {
                return JsNumber.Create(i);
            }

            if (value.TryGetValue(out string? s))
            {
                return JsString.Create(s);
            }

            return JsString.Create(value.ToJsonString());
        }

        if (node is System.Text.Json.Nodes.JsonArray arr)
        {
            JsValue[] items = new JsValue[arr.Count];
            for (int index = 0; index < arr.Count; index++)
            {
                items[index] = JsonNodeToScript(engine, arr[index]);
            }

            JsArray jsArr = new(engine, items);
            Freeze(engine, jsArr);
            return jsArr;
        }

        if (node is System.Text.Json.Nodes.JsonObject obj)
        {
            JsObject jsObj = new(engine);
            foreach (KeyValuePair<string, System.Text.Json.Nodes.JsonNode?> entry in obj)
            {
                jsObj.DefineOwnProperty(entry.Key, new PropertyDescriptor(JsonNodeToScript(engine, entry.Value), writable: true, enumerable: true, configurable: true));
            }

            Freeze(engine, jsObj);
            return jsObj;
        }

        return JsValue.Null;
    }

    internal static JsValue ToScript(Engine engine, ScriptArg value)
    {
        if (value.JsonValue is JsonElement json)
        {
            return ScriptSchema.ToScript(engine, json);
        }

        if (value.CharacterId is string characterId)
        {
            return EngineHandles.TryGetValue(engine, out CharacterHandles? handles)
                ? handles.HandleOrNull(characterId)
                : JsValue.Null;
        }

        if (value.CharacterIds is IReadOnlyList<string> characterIds)
        {
            if (EngineHandles.TryGetValue(engine, out CharacterHandles? handles))
            {
                return handles.Handles(characterIds);
            }

            JsArray empty = new(engine, []);
            Freeze(engine, empty);
            return empty;
        }

        if (value.RecordFields is IReadOnlyList<(string Name, ScriptArg Value)> record)
        {
            return Fields(engine, record);
        }

        if (value.RecordList is IReadOnlyList<IReadOnlyList<(string Name, ScriptArg Value)>> records)
        {
            JsArray list = new(engine, records.Select(entry => Fields(engine, entry)).ToArray());
            Freeze(engine, list);
            return list;
        }

        if (value.Many is IReadOnlyList<Value> many)
        {
            JsArray list = new(engine, many.Select(ScriptValues.ToScript).ToArray());
            Freeze(engine, list);
            return list;
        }

        return value.One is Value one ? ScriptValues.ToScript(one) : JsValue.Null;
    }

    internal static void Freeze(Engine engine, ObjectInstance value)
    {
        engine.Call(engine.Global.Get("Object").AsObject().Get("freeze"), JsValue.Undefined, [value]);
    }

    internal static void Function(Engine engine, string name, int length, Func<JsValue[], JsValue> body)
    {
        engine.SetValue(name, (JsValue)new ClrFunction(engine, name, (_, args) => body(args), length));
    }

    internal static JsValue Arg(JsValue[] args, int index) => index < args.Length ? args[index] : JsValue.Undefined;

    internal static string Text(JsValue[] args, int index, string what)
    {
        JsValue value = Arg(args, index);
        return value.IsString() ? value.AsString() : throw new ScriptValueException($"{what} must be a string, but the script gave {value}");
    }

    internal static string Names(IEnumerable<string> names)
    {
        List<string> list = names.ToList();
        return list.Count == 0 ? "(none)" : string.Join(", ", list);
    }

    internal sealed record HookRegistration(JsValue? When, JsValue Run);

    internal sealed record CommandExtensionRegistration(JsValue Decide, JsValue Run);

    internal sealed record CommandFormRegistration(string Verb, string Syntax, string Description, string? Gate, JsValue Decide, JsValue Run);

    internal sealed record BehaviorRegistration(JsValue? Start, CommandExtensionRegistration? Verb, Dictionary<string, JsValue> Timers);

    /// <summary>The handlers a module's scripts registered in one engine.</summary>
    internal sealed class Handlers
    {
        private bool _sealed;

        public void Seal(Engine engine)
        {
            if (_sealed)
            {
                return;
            }

            _sealed = true;
            string[] names = ["hook", "extendCommand", "addCommandForm", "on", "timer", "behavior", "exportQuery", "exportAction", "simulation", "project", "command"];
            foreach (string name in names)
            {
                string captured = name;
                Function(engine, name, 0, _ => throw new ScriptValueException($"{captured}() runs only at a script's top level, not inside a handler"));
            }
        }
        public Dictionary<string, HookRegistration> Hooks { get; } = new(StringComparer.Ordinal);

        public Dictionary<(string Verb, string? Owner), CommandExtensionRegistration> CommandExtensions { get; } = [];

        public List<CommandFormRegistration> CommandForms { get; } = [];

        public Dictionary<string, BehaviorRegistration> Behaviors { get; } = new(StringComparer.Ordinal);

        /// <summary>Each simulation's <c>wake</c>.</summary>
        public Dictionary<string, JsValue> Simulations { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, JsValue> Events { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, JsValue> Timers { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, JsValue> Commands { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, JsValue> ExportedQueries { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, JsValue> ExportedActions { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, JsValue> Views { get; } = new(StringComparer.Ordinal);

        public List<(string Name, IReadOnlyList<string> Reads)> ViewReads { get; } = [];

        public HashSet<string> HiddenCommands { get; } = new(StringComparer.Ordinal);

        public HashSet<string> ZeroCostCommands { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, ScriptCommandInfo> CommandHelp { get; } = new(StringComparer.Ordinal);

        public static Handlers Install(Engine engine)
        {
            Handlers handlers = new();
            Function(engine, "hook", 2, args =>
            {
                string key = Text(args, 0, "hook's name");
                JsValue second = Arg(args, 1);
                HookRegistration registration;
                if (second.IsObject() && second.AsObject() is Jint.Native.Function.Function)
                {
                    registration = new HookRegistration(null, second);
                }
                else if (second.IsObject() && !second.IsArray() && !second.IsCallable())
                {
                    ObjectInstance obj = second.AsObject();
                    foreach (JsValue propKey in obj.GetOwnPropertyKeys(Types.String))
                    {
                        if (!obj.GetOwnProperty(propKey).Enumerable)
                        {
                            continue;
                        }

                        string propName = propKey.AsString();
                        if (propName is not ("when" or "run"))
                        {
                            throw new ScriptValueException($"hook(\"{key}\", {{ when, run }}) has unknown property '{propName}'; allowed properties: when, run");
                        }
                    }

                    JsValue whenFn = obj.Get("when");
                    JsValue runFn = obj.Get("run");
                    if (!whenFn.IsObject() || whenFn.AsObject() is not Jint.Native.Function.Function)
                    {
                        throw new ScriptValueException($"hook(\"{key}\", {{ when, run }}) needs a function for \"when\"");
                    }

                    if (!runFn.IsObject() || runFn.AsObject() is not Jint.Native.Function.Function)
                    {
                        throw new ScriptValueException($"hook(\"{key}\", {{ when, run }}) needs a function for \"run\"");
                    }

                    registration = new HookRegistration(whenFn, runFn);
                }
                else
                {
                    throw new ScriptValueException($"hook(\"{key}\", handler) needs a function or {{ when, run }} object");
                }

                if (!handlers.Hooks.TryAdd(key, registration))
                {
                    throw new ScriptValueException($"hook(\"{key}\", ...) is registered twice");
                }

                return JsValue.Undefined;
            });
            Function(engine, "extendCommand", 2, args =>
            {
                string verb = Text(args, 0, "extendCommand's verb").Trim().ToLowerInvariant();
                JsValue second = Arg(args, 1);
                if (!second.IsObject() || second.IsArray() || second.IsCallable())
                {
                    throw new ScriptValueException($"extendCommand(\"{verb}\", {{ owner?, decide, run }}) needs an object with decide and run functions");
                }

                ObjectInstance obj = second.AsObject();
                string? owner = null;
                foreach (JsValue propKey in obj.GetOwnPropertyKeys(Types.String))
                {
                    if (!obj.GetOwnProperty(propKey).Enumerable)
                    {
                        continue;
                    }

                    string propName = propKey.AsString();
                    if (propName is not ("owner" or "decide" or "run"))
                    {
                        throw new ScriptValueException($"extendCommand(\"{verb}\", {{ owner?, decide, run }}) has unknown property '{propName}'; allowed properties: owner, decide, run");
                    }
                }

                JsValue ownerVal = obj.Get("owner");
                if (!ownerVal.IsUndefined() && !ownerVal.IsNull())
                {
                    if (!ownerVal.IsString() || string.IsNullOrWhiteSpace(ownerVal.AsString()))
                    {
                        throw new ScriptValueException($"extendCommand(\"{verb}\", {{ owner, ... }}) requires a non-empty string for \"owner\"");
                    }

                    owner = ownerVal.AsString().Trim();
                }

                JsValue decideFn = obj.Get("decide");
                JsValue runFn = obj.Get("run");
                if (!decideFn.IsObject() || decideFn.AsObject() is not Jint.Native.Function.Function)
                {
                    throw new ScriptValueException($"extendCommand(\"{verb}\", {{ owner?, decide, run }}) needs a function for \"decide\"");
                }

                if (!runFn.IsObject() || runFn.AsObject() is not Jint.Native.Function.Function)
                {
                    throw new ScriptValueException($"extendCommand(\"{verb}\", {{ owner?, decide, run }}) needs a function for \"run\"");
                }

                if (!handlers.CommandExtensions.TryAdd((verb, owner), new CommandExtensionRegistration(decideFn, runFn)))
                {
                    string scope = owner is null ? "" : $" for owner \"{owner}\"";
                    throw new ScriptValueException($"extendCommand(\"{verb}\", ...){scope} is registered twice");
                }

                return JsValue.Undefined;
            });
            Function(engine, "addCommandForm", 2, args =>
            {
                string verb = Text(args, 0, "addCommandForm's verb").Trim().ToLowerInvariant();
                JsValue second = Arg(args, 1);
                if (!second.IsObject() || second.IsArray() || second.IsCallable())
                {
                    throw new ScriptValueException($"addCommandForm(\"{verb}\", {{ syntax, description, gate?, decide, run }}) needs an object with syntax, description, decide, and run");
                }

                ObjectInstance obj = second.AsObject();
                foreach (JsValue propKey in obj.GetOwnPropertyKeys(Types.String))
                {
                    if (!obj.GetOwnProperty(propKey).Enumerable)
                    {
                        continue;
                    }

                    string propName = propKey.AsString();
                    if (propName is not ("syntax" or "description" or "gate" or "decide" or "run"))
                    {
                        throw new ScriptValueException($"addCommandForm(\"{verb}\", ...) has unknown property '{propName}'; allowed properties: syntax, description, gate, decide, run");
                    }
                }

                JsValue syntaxVal = obj.Get("syntax");
                if (!syntaxVal.IsString() || string.IsNullOrWhiteSpace(syntaxVal.AsString()))
                {
                    throw new ScriptValueException($"addCommandForm(\"{verb}\", ...) requires a non-empty string for \"syntax\"");
                }

                JsValue descVal = obj.Get("description");
                if (!descVal.IsString() || string.IsNullOrWhiteSpace(descVal.AsString()))
                {
                    throw new ScriptValueException($"addCommandForm(\"{verb}\", ...) requires a non-empty string for \"description\"");
                }

                string? gate = null;
                JsValue gateVal = obj.Get("gate");
                if (!gateVal.IsUndefined() && !gateVal.IsNull())
                {
                    if (!gateVal.IsString() || string.IsNullOrWhiteSpace(gateVal.AsString()))
                    {
                        throw new ScriptValueException($"addCommandForm(\"{verb}\", ...) requires a non-empty string for \"gate\"");
                    }

                    gate = gateVal.AsString().Trim();
                }

                JsValue decideFn = obj.Get("decide");
                JsValue runFn = obj.Get("run");
                if (!decideFn.IsObject() || decideFn.AsObject() is not Jint.Native.Function.Function)
                {
                    throw new ScriptValueException($"addCommandForm(\"{verb}\", ...) needs a function for \"decide\"");
                }

                if (!runFn.IsObject() || runFn.AsObject() is not Jint.Native.Function.Function)
                {
                    throw new ScriptValueException($"addCommandForm(\"{verb}\", ...) needs a function for \"run\"");
                }

                handlers.CommandForms.Add(new CommandFormRegistration(verb, syntaxVal.AsString().Trim(), descVal.AsString().Trim(), gate, decideFn, runFn));
                return JsValue.Undefined;
            });
            Function(engine, "behavior", 2, args =>
            {
                string name = Text(args, 0, "behavior's name");
                JsValue second = Arg(args, 1);
                if (!second.IsObject() || second.IsArray() || second.IsCallable())
                {
                    throw new ScriptValueException($"behavior(\"{name}\", {{ start?, verb?, timers? }}) needs an object with an optional verb {{ decide, run }} and optional timers {{ <name>: handler }}");
                }

                ObjectInstance obj = second.AsObject();
                JsValue? start = null;
                CommandExtensionRegistration? verb = null;
                Dictionary<string, JsValue> timers = new(StringComparer.Ordinal);
                foreach (JsValue propKey in obj.GetOwnPropertyKeys(Types.String))
                {
                    if (!obj.GetOwnProperty(propKey).Enumerable)
                    {
                        continue;
                    }

                    string propName = propKey.AsString();
                    JsValue propValue = obj.Get(propName);
                    if (propValue.IsUndefined())
                    {
                        continue;
                    }

                    if (propName == "start")
                    {
                        start = propValue.IsObject() && propValue.AsObject() is Jint.Native.Function.Function
                            ? propValue
                            : throw new ScriptValueException($"behavior(\"{name}\", {{ start }}) needs a function as its start handler");
                    }
                    else if (propName == "verb")
                    {
                        if (!propValue.IsObject() || propValue.IsArray() || propValue.IsCallable())
                        {
                            throw new ScriptValueException($"behavior(\"{name}\", {{ verb }}) needs verb to be {{ decide, run }}");
                        }

                        ObjectInstance verbObj = propValue.AsObject();
                        foreach (JsValue verbKey in verbObj.GetOwnPropertyKeys(Types.String))
                        {
                            if (verbObj.GetOwnProperty(verbKey).Enumerable && verbKey.AsString() is not ("decide" or "run"))
                            {
                                throw new ScriptValueException($"behavior(\"{name}\", {{ verb: {{ decide, run }} }}) has unknown property '{verbKey.AsString()}'; allowed properties: decide, run");
                            }
                        }

                        JsValue decideFn = verbObj.Get("decide");
                        JsValue runFn = verbObj.Get("run");
                        if (!decideFn.IsObject() || decideFn.AsObject() is not Jint.Native.Function.Function
                            || !runFn.IsObject() || runFn.AsObject() is not Jint.Native.Function.Function)
                        {
                            throw new ScriptValueException($"behavior(\"{name}\", {{ verb: {{ decide, run }} }}) needs functions for both decide and run");
                        }

                        verb = new CommandExtensionRegistration(decideFn, runFn);
                    }
                    else if (propName == "timers")
                    {
                        if (!propValue.IsObject() || propValue.IsArray() || propValue.IsCallable())
                        {
                            throw new ScriptValueException($"behavior(\"{name}\", {{ timers }}) needs timers to be an object of timer names to handlers");
                        }

                        ObjectInstance timersObj = propValue.AsObject();
                        foreach (JsValue timerKey in timersObj.GetOwnPropertyKeys(Types.String))
                        {
                            if (!timersObj.GetOwnProperty(timerKey).Enumerable)
                            {
                                continue;
                            }

                            JsValue handler = timersObj.Get(timerKey);
                            if (!handler.IsObject() || handler.AsObject() is not Jint.Native.Function.Function)
                            {
                                throw new ScriptValueException($"behavior(\"{name}\", {{ timers: {{ {timerKey.AsString()} }} }}) needs a function as the timer's handler");
                            }

                            timers[timerKey.AsString()] = handler;
                        }
                    }
                    else
                    {
                        throw new ScriptValueException($"behavior(\"{name}\", ...) has unknown property '{propName}'; allowed properties: start, verb, timers");
                    }
                }

                if (!handlers.Behaviors.TryAdd(name, new BehaviorRegistration(start, verb, timers)))
                {
                    throw new ScriptValueException($"behavior(\"{name}\", ...) is registered twice");
                }

                return JsValue.Undefined;
            });
            RegisterSimulations(engine, handlers.Simulations);
            Register(engine, "on", handlers.Events);
            Register(engine, "timer", handlers.Timers);
            Register(engine, "exportQuery", handlers.ExportedQueries);
            Register(engine, "exportAction", handlers.ExportedActions);
            Function(engine, "project", 2, args =>
            {
                string key = Text(args, 0, "project's name");
                JsValue second = Arg(args, 1);
                JsValue third = Arg(args, 2);
                List<string> reads = [];
                JsValue handler;
                if (second.IsObject() && second.AsObject() is Jint.Native.Function.Function && third.IsUndefined())
                {
                    handler = second;
                }
                else if (second.IsObject() && !second.IsArray() && !second.IsCallable())
                {
                    ObjectInstance optObj = second.AsObject();
                    foreach (JsValue propKey in optObj.GetOwnPropertyKeys(Types.String))
                    {
                        if (!optObj.GetOwnProperty(propKey).Enumerable)
                        {
                            continue;
                        }

                        string propName = propKey.AsString();
                        JsValue propVal = optObj.Get(propName);
                        if (propVal.IsUndefined())
                        {
                            continue;
                        }

                        if (propName != "reads")
                        {
                            throw new ScriptValueException($"project(\"{key}\", options, handler) has unknown option '{propName}'; allowed option: reads");
                        }

                        if (!propVal.IsArray())
                        {
                            throw new ScriptValueException($"project(\"{key}\", {{ reads }}, handler) expects \"reads\" to be an array of registered domain slice keys");
                        }

                        ArrayInstance arr = propVal.AsArray();
                        uint len = (uint)arr.Get("length").AsNumber();
                        for (uint i = 0; i < len; i++)
                        {
                            JsValue item = arr.Get(i.ToString(CultureInfo.InvariantCulture));
                            if (!item.IsString() || string.IsNullOrWhiteSpace(item.AsString()))
                            {
                                throw new ScriptValueException($"project(\"{key}\", {{ reads }}, handler) reads[{i}] must be a non-empty slice key string");
                            }

                            string sliceName = item.AsString();
                            if (!reads.Contains(sliceName, StringComparer.Ordinal))
                            {
                                reads.Add(sliceName);
                            }
                        }
                    }

                    handler = third;
                }
                else
                {
                    throw new ScriptValueException($"project(\"{key}\", ...) expects (name, handler) or (name, {{ reads: [...] }}, handler)");
                }

                if (!handler.IsObject() || handler.AsObject() is not Jint.Native.Function.Function)
                {
                    throw new ScriptValueException($"project(\"{key}\", ...) needs a function as its handler");
                }

                if (!handlers.Views.TryAdd(key, handler))
                {
                    throw new ScriptValueException($"project(\"{key}\", ...) is registered twice");
                }

                handlers.ViewReads.Add((key, reads));
                return JsValue.Undefined;
            });
            Function(engine, "command", 2, args =>
            {
                string key = Text(args, 0, "command's name");
                JsValue handler = Arg(args, 1);
                if (!handler.IsObject() || handler.AsObject() is not Jint.Native.Function.Function)
                {
                    throw new ScriptValueException($"command(\"{key}\", handler) needs a function as its handler");
                }

                if (!handlers.Commands.TryAdd(key, handler))
                {
                    throw new ScriptValueException($"command(\"{key}\", ...) is registered twice");
                }

                JsValue options = Arg(args, 2);
                if (options.IsObject() && !options.IsArray() && !options.IsCallable())
                {
                    ObjectInstance optObj = options.AsObject();
                    JsValue hidden = optObj.Get("hidden");
                    if (hidden.IsBoolean() && hidden.AsBoolean())
                    {
                        handlers.HiddenCommands.Add(key);
                    }

                    JsValue costsTime = optObj.Get("costs_time");
                    if (costsTime.IsBoolean() && !costsTime.AsBoolean())
                    {
                        handlers.ZeroCostCommands.Add(key);
                    }

                    JsValue usageVal = optObj.Get("usage");
                    string? usage = usageVal.IsString() && !string.IsNullOrWhiteSpace(usageVal.AsString())
                        ? usageVal.AsString().Trim()
                        : null;
                    JsValue descVal = optObj.Get("description");
                    string? description = descVal.IsString() && !string.IsNullOrWhiteSpace(descVal.AsString())
                        ? descVal.AsString().Trim()
                        : null;
                    if (usage is not null || description is not null)
                    {
                        handlers.CommandHelp[key] = new ScriptCommandInfo(usage, description);
                    }
                }

                return JsValue.Undefined;
            });
            return handlers;
        }

        private static void Register(Engine engine, string name, Dictionary<string, JsValue> into)
        {
            Function(engine, name, 2, args =>
            {
                string key = Text(args, 0, $"{name}'s name");
                JsValue handler = Arg(args, 1);
                if (!handler.IsObject() || handler.AsObject() is not Jint.Native.Function.Function)
                {
                    throw new ScriptValueException($"{name}(\"{key}\", handler) needs a function as its handler");
                }

                if (!into.TryAdd(key, handler))
                {
                    throw new ScriptValueException($"{name}(\"{key}\", ...) is registered twice");
                }

                return JsValue.Undefined;
            });
        }
    }
}

/// <summary>One module's loaded scripts and what they handle.</summary>
public sealed class ModuleScriptsLoaded(string id, ScriptProgram program, ModuleScripts declared, IReadOnlySet<string> visibleModules)
{
    public string Id => id;

    public ScriptProgram Program => program;

    public ModuleScripts Declared => declared;

    /// <summary>Module IDs directly visible to this module's scripts (itself plus its direct <c>requires</c>).</summary>
    public IReadOnlySet<string> VisibleModules => visibleModules;

    public HashSet<string> Hooks { get; } = new(StringComparer.Ordinal);

    /// <summary>Subset of <see cref="Hooks"/> registered with the two-phase <c>{ when, run }</c> form.</summary>
    public HashSet<string> TwoPhaseHooks { get; } = new(StringComparer.Ordinal);

    /// <summary>Built-in domain command verbs extended via <c>extendCommand(verb, { owner?, decide, run })</c>.</summary>
    public HashSet<string> CommandExtensions { get; } = new(StringComparer.Ordinal);

    /// <summary>Module-added command syntax forms registered via <c>addCommandForm(verb, { syntax, description, gate?, decide, run })</c>.</summary>
    public List<ScriptCommandFormInfo> CommandForms { get; } = [];

    public HashSet<string> Events { get; } = new(StringComparer.Ordinal);

    /// <summary>Qualified exported typed event names (<c>"&lt;module&gt;:&lt;event&gt;"</c>) its scripts subscribe to via <c>on(...)</c>.</summary>
    public HashSet<string> ExportedEvents { get; } = new(StringComparer.Ordinal);

    /// <summary>Local names of pure read-only queries exported via <c>exportQuery(name, ...)</c>.</summary>
    public HashSet<string> ExportedQueries { get; } = new(StringComparer.Ordinal);

    /// <summary>Local names of queued actions exported via <c>exportAction(name, ...)</c>.</summary>
    public HashSet<string> ExportedActions { get; } = new(StringComparer.Ordinal);

    /// <summary>Pure <c>project()</c> views registered by this module, mapped to their declared domain slice reads.</summary>
    public Dictionary<string, IReadOnlyList<string>> Views { get; } = new(StringComparer.Ordinal);

    /// <summary>View names in registration order.</summary>
    public List<string> ViewOrder { get; } = [];

    public HashSet<string> Timers { get; } = new(StringComparer.Ordinal);

    /// <summary>The declared behaviors its scripts implement with <c>behavior(name, ...)</c>, by local name.</summary>
    public Dictionary<string, LoadedBehavior> Behaviors { get; } = new(StringComparer.Ordinal);

    /// <summary>The command verbs its scripts handle.</summary>
    public HashSet<string> Commands { get; } = new(StringComparer.Ordinal);

    /// <summary>Subset of <see cref="Commands"/> registered with <c>{ hidden: true }</c> (callable, omitted from player-facing command lists).</summary>
    public HashSet<string> HiddenCommands { get; } = new(StringComparer.Ordinal);

    /// <summary>Subset of <see cref="Commands"/> registered with <c>{ costs_time: false }</c> (zero exploration turns, zero dice, zero command-counter advance).</summary>
    public HashSet<string> ZeroCostCommands { get; } = new(StringComparer.Ordinal);

    /// <summary>Optional <c>usage</c> and <c>description</c> metadata registered via <c>command(verb, handler, options)</c> for <c>help &lt;verb&gt;</c>.</summary>
    public Dictionary<string, ScriptCommandInfo> CommandHelp { get; } = new(StringComparer.Ordinal);

    /// <summary>Pool of frozen reusable Jint runtimes for pure-top-level scripts (#12774).</summary>
    internal ConcurrentStack<PooledScriptRuntime> RuntimePool { get; } = new();
}

internal sealed class ScriptCallFrame
{
    public HostInstallPolicy Policy { get; private set; } = HostInstallPolicy.LoadOnly;
    public DomainContext? Context { get; private set; }
    public DomainContext? ReadContext { get; private set; }
    public DomainContext? CommitContext { get; private set; }
    public List<Func<DomainContext, bool>>? Effects { get; private set; }
    public List<(string EventKey, JsonElement Payload)>? PostCommitEvents { get; private set; }
    public Action? OnExternalRead { get; private set; }
    public Action<ModuleScriptsLoaded>? OnQuery { get; private set; }
    public ModuleScriptState? ModuleState { get; private set; }
    public CharacterHandles? Handles { get; set; }

    public DomainContext? ProjectionContext => ReadContext ?? Context;

    public DomainContext? EffectContext => CommitContext ?? Context;

    public void Bind(
        HostInstallPolicy policy,
        DomainContext context,
        ModuleScriptsLoaded module,
        List<Func<DomainContext, bool>> effects,
        List<(string EventKey, JsonElement Payload)> postCommitEvents,
        Action? onExternalRead,
        DomainContext? readContext,
        DomainContext? commitContext,
        Action<ModuleScriptsLoaded>? onQuery)
    {
        Policy = policy;
        Context = context;
        ReadContext = readContext;
        CommitContext = commitContext;
        Effects = effects;
        PostCommitEvents = postCommitEvents;
        OnExternalRead = onExternalRead;
        OnQuery = onQuery;
        ModuleState = context.State.Get(ScriptsSection.Instance).Of(module.Id);
        Handles?.Bind(context, commitContext ?? context, effects, onExternalRead);
    }

    public void Clear()
    {
        Policy = HostInstallPolicy.LoadOnly;
        Context = null;
        ReadContext = null;
        CommitContext = null;
        Effects = null;
        PostCommitEvents = null;
        OnExternalRead = null;
        OnQuery = null;
        ModuleState = null;
        Handles?.Clear();
    }
}

internal sealed class PooledScriptRuntime(Engine engine, ScriptSet.Handlers handlers, ScriptCallFrame frame)
{
    public Engine Engine => engine;

    public ScriptSet.Handlers Handlers => handlers;

    public ScriptCallFrame Frame => frame;
}

/// <summary>A behavior a module's scripts implement: its declaration and what its script registered.</summary>
public sealed class LoadedBehavior(string qualifiedId, ScriptBehavior declared, bool hasStart, bool hasVerb, IReadOnlySet<string> timers)
{
    /// <summary><c>module:name</c>.</summary>
    public string QualifiedId => qualifiedId;

    public ScriptBehavior Declared => declared;

    /// <summary>Whether it registered a <c>start</c> handler, run when a character is created with it.</summary>
    public bool HasStart => hasStart;

    /// <summary>Whether it registered a <c>verb: { decide, run }</c> handler.</summary>
    public bool HasVerb => hasVerb;

    /// <summary>The instance timers it registered.</summary>
    public IReadOnlySet<string> Timers => timers;
}

/// <summary>Optional help text registered on a module script command.</summary>
public sealed record ScriptCommandInfo(string? Usage, string? Description);

/// <summary>Metadata for a module-added command syntax form registered via <c>addCommandForm</c>.</summary>
public sealed record ScriptCommandFormInfo(string ModuleId, string Verb, string Syntax, string Description, string? Gate);

/// <summary>Capability category tagged on each host function where it is installed, replacing hand-kept refusal lists.</summary>
internal enum ScriptFuncKind
{
    Read,
    Output,
    StateWrite,
    WorldEffect,
    Dice,
}

/// <summary>Access policy governing which tagged host functions run or refuse in one Jint engine.</summary>
internal sealed class HostInstallPolicy
{
    private enum ModeKind
    {
        Full,
        LoadOnly,
        ReadOnly,
        ProjectView,
        ZeroCost,
        NoDice,
        Wake,
    }

    private readonly ModeKind _mode;
    private readonly string? _reason;

    private HostInstallPolicy(ModeKind mode, string? reason = null)
    {
        _mode = mode;
        _reason = reason;
    }

    public static HostInstallPolicy Full { get; } = new(ModeKind.Full);

    public static HostInstallPolicy LoadOnly { get; } = new(ModeKind.LoadOnly);

    public static HostInstallPolicy Wake { get; } = new(ModeKind.Wake);

    public static HostInstallPolicy ReadOnly(string reason) => new(ModeKind.ReadOnly, reason);

    public static HostInstallPolicy ProjectView(string viewName) => new(ModeKind.ProjectView, viewName);

    public static HostInstallPolicy ZeroCost(string reason) => new(ModeKind.ZeroCost, reason);

    public static HostInstallPolicy NoDice(string reason) => new(ModeKind.NoDice, reason);

    public bool IsLoadOnly => _mode == ModeKind.LoadOnly;

    public string? RefusalFor(string name, ScriptFuncKind kind, bool allowInView, bool allowInWake) => _mode switch
    {
        ModeKind.LoadOnly => $"{name}() runs only inside a hook, event, timer, command, query or action handler, not at a script's top level",
        ModeKind.ReadOnly when kind != ScriptFuncKind.Read => $"{name}() can't run here: {_reason}, which may only read its state and input",
        ModeKind.ProjectView when !allowInView => $"{name}() can't run inside project(\"{_reason}\"): declare needed domain slices in project(\"{_reason}\", {{ reads: [...] }}, (state, reads) => ...) instead",
        ModeKind.ProjectView when kind != ScriptFuncKind.Read => $"{name}() can't run here: project(\"{_reason}\") view is read-only, which may only read its state and input",
        ModeKind.ZeroCost when kind is ScriptFuncKind.WorldEffect or ScriptFuncKind.Dice => $"{name}() can't run here: {_reason}, which may only read state/slices/queries, set() its own script state, and say()",
        ModeKind.NoDice when kind == ScriptFuncKind.Dice => $"{name}() can't run here: {_reason}",
        ModeKind.Wake when !allowInWake => $"{name}() can't run in a wake: ask with group.request(name, ...), whose answer comes in group.replies",
        _ => null,
    };
}

/// <summary>Installs host functions tagged with their <see cref="ScriptFuncKind"/> under a dynamic <see cref="HostInstallPolicy"/>.</summary>
internal sealed class ScriptHostInstaller(Engine engine, Func<HostInstallPolicy> policyOf)
{
    public Engine Engine { get; } = engine;

    public void Install(string name, int length, ScriptFuncKind kind, Func<JsValue[], JsValue> body, bool allowInView = true, bool allowInWake = true)
    {
        ScriptSet.Function(Engine, name, length, args =>
        {
            if (policyOf().RefusalFor(name, kind, allowInView, allowInWake) is string refusal)
            {
                throw new ScriptValueException(refusal);
            }

            return body(args);
        });
    }

    public void InstallNamespaceQuery(ScriptNamespaceQuery query, JsObject? space, int requiredCount, Func<JsValue[], JsValue> body)
    {
        ClrFunction fn = new(Engine, query.Name, (_, args) =>
        {
            if (policyOf().RefusalFor(query.QualifiedName, ScriptFuncKind.Read, allowInView: true, allowInWake: true) is string refusal)
            {
                throw new ScriptValueException(refusal);
            }

            return body(args);
        }, requiredCount);
        if (space is null)
        {
            Engine.SetValue(query.Name, fn);
        }
        else
        {
            space.Set(query.Name, fn);
        }
    }
}
