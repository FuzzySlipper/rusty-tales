using System.Text;
using Jint;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;

namespace RustyTales.Sdk.Scripts;

public sealed partial class ScriptSet
{
    /// <summary>The behaviors <paramref name="modules"/> declare, by qualified ID.</summary>
    public static Dictionary<string, (string Module, ScriptBehavior Behavior)> BehaviorCatalog(IEnumerable<ModuleManifest> modules)
    {
        Dictionary<string, (string Module, ScriptBehavior Behavior)> catalog = new(StringComparer.Ordinal);
        foreach (ModuleManifest manifest in modules)
        {
            foreach (ScriptBehavior behavior in manifest.Scripts?.BehaviorsOrEmpty ?? [])
            {
                catalog[$"{manifest.Id}:{behavior.Name}"] = (manifest.Id, behavior);
            }
        }

        return catalog;
    }

    /// <summary>
    /// Loads the compiled JavaScript of every module with <c>scripts</c>, runs
    /// each once to learn the hooks, events, timers, commands and exports it
    /// handles, and checks them against the registered surface and declared
    /// module contracts. Problems name the module and file.
    /// </summary>
    /// <param name="hostVerbs">The host's own command verbs, which a script command may not take.</param>
    /// <param name="talesVersion">Optional Rusty Tales version override for compatibility checks; defaults to <see cref="TalesVersion.Current"/>.</param>
    public static ScriptSet Load(IReadOnlyList<ModuleManifest> modules, DomainRegistry registry, List<ModuleDiagnostic> problems, IReadOnlySet<string>? hostVerbs = null, ModuleVersion? talesVersion = null)
    {
        ModuleVersion runningTales = talesVersion ?? TalesVersion.Current;
        Dictionary<string, ModuleManifest> manifestsById = modules.ToDictionary(manifest => manifest.Id, manifest => manifest, StringComparer.Ordinal);
        Dictionary<string, HashSet<string>> transitiveRequires = ComputeTransitiveRequires(modules);
        List<ModuleScriptsLoaded> loaded = [];
        Dictionary<string, List<ModuleScriptsLoaded>> hookCandidates = new(StringComparer.Ordinal);
        Dictionary<(string Verb, string Owner), List<(ModuleScriptsLoaded Module, string? RegisteredOwner)>> extensionCandidates = [];
        Dictionary<(string Verb, string GateKey), List<(ModuleScriptsLoaded Module, int FormIndex)>> formCandidates = [];
        List<ScriptCommandFormInfo> formCatalog = [];
        Dictionary<string, CommandGate> gatesById = registry.Gates.ToDictionary(g => g.Kind, g => g, StringComparer.Ordinal);
        Dictionary<string, string> commandOwners = new(StringComparer.Ordinal);
        foreach (ModuleManifest manifest in modules)
        {
            if (manifest.Scripts is not ModuleScripts declared)
            {
                continue;
            }

            int before = problems.Count;
            if (manifest.Source.Contains(ModuleScripts.CompiledMetadataPath))
            {
                string metaText = Encoding.UTF8.GetString(manifest.Source.Read(ModuleScripts.CompiledMetadataPath));
                if (!ModuleScripts.TryReadCompiledTalesVersion(metaText, out ModuleVersion compiledFor))
                {
                    problems.Add(new ModuleDiagnostic(
                        "script.compiled-meta",
                        $"{ModuleScripts.CompiledMetadataPath} is malformed. Run `tales module validate {manifest.Source.Location}` to recompile the module's scripts.",
                        manifest.Id,
                        manifest.Source.PathOf(ModuleScripts.CompiledMetadataPath),
                        "$.tales"));
                }
                else if (!TalesVersion.IsSupported(compiledFor, runningTales))
                {
                    problems.Add(new ModuleDiagnostic(
                        "script.tales-version",
                        $"Module '{manifest.Id}' has scripts compiled for Rusty Tales {compiledFor} or newer, but this build is Rusty Tales {runningTales}. Upgrade Rusty Tales to {compiledFor} ({TalesVersion.ReleaseTagFor(compiledFor)}) or newer.",
                        manifest.Id,
                        manifest.Source.PathOf(ModuleScripts.CompiledMetadataPath),
                        "$.tales"));
                }
            }

            List<ScriptFile> files = [];
            foreach (string source in declared.Files)
            {
                string compiled = ModuleScripts.CompiledPath(source);
                if (!manifest.Source.Contains(source) && !manifest.Source.Contains(compiled))
                {
                    problems.Add(new ModuleDiagnostic("script.missing", $"The script {source} listed in \"scripts.files\" isn't in the module.", manifest.Id, manifest.ManifestPath, "$.scripts.files"));
                }
                else if (!manifest.Source.Contains(compiled))
                {
                    problems.Add(new ModuleDiagnostic("script.not-compiled", $"{source} has no compiled {compiled}. Run `tales module validate {manifest.Source.Location}` to typecheck and compile the module's scripts (it needs Node.js); a packed module carries them already.", manifest.Id, manifest.Source.PathOf(source)));
                }
                else if (manifest.Source is DirectoryModuleSource
                    && manifest.Source.Contains(source)
                    && File.GetLastWriteTimeUtc(manifest.Source.PathOf(source)) > File.GetLastWriteTimeUtc(manifest.Source.PathOf(compiled)))
                {
                    problems.Add(new ModuleDiagnostic("script.stale", $"{source} is newer than its compiled {compiled}. Run `tales module validate {manifest.Source.Location}` to compile the module's scripts again.", manifest.Id, manifest.Source.PathOf(source)));
                }
                else
                {
                    files.Add(new ScriptFile(compiled, Encoding.UTF8.GetString(manifest.Source.Read(compiled))));
                }
            }

            ScriptProgram? program = problems.Count == before ? ScriptProgram.Prepare(manifest.Id, manifest.Source.Location, files, problems) : null;
            if (program is null)
            {
                continue;
            }

            HashSet<string> visibleModules = new(StringComparer.Ordinal) { manifest.Id };
            foreach (ModuleRequirement requirement in manifest.Requires)
            {
                visibleModules.Add(requirement.Id);
            }

            ModuleScriptsLoaded module = new(manifest.Id, program, declared, visibleModules);
            Engine engine = ScriptProgram.Open();
            Handlers handlers = Handlers.Install(engine);
            InstallHost(engine, HostInstallPolicy.LoadOnly, registry, owner: null, context: null, module: null, effects: null, postCommitEvents: null);
            try
            {
                program.Run(engine);
            }
            catch (Exception error) when (ScriptProgram.Describe(error) is string reason)
            {
                problems.Add(new ModuleDiagnostic("script.load", $"Running the module's scripts failed: {reason}.", manifest.Id, manifest.Source.Location));
                continue;
            }

            foreach ((string hook, HookRegistration registration) in handlers.Hooks)
            {
                if (registry.HookPoints.All(registered => registered.Name != hook))
                {
                    problems.Add(new ModuleDiagnostic("script.unknown-hook", $"The scripts answer hook \"{hook}\", which no registered domain has. Hooks: {Names(registry.HookPoints.Select(h => h.Name))} (`tales schema scripts`).", manifest.Id, manifest.Source.Location));
                }
                else
                {
                    module.Hooks.Add(hook);
                    if (registration.When is not null)
                    {
                        module.TwoPhaseHooks.Add(hook);
                    }

                    if (!hookCandidates.TryGetValue(hook, out List<ModuleScriptsLoaded>? owners))
                    {
                        owners = [];
                        hookCandidates[hook] = owners;
                    }

                    owners.Add(module);
                }
            }

            foreach (((string extVerb, string? extOwner), _) in handlers.CommandExtensions)
            {
                if (!registry.ExtensibleOwnersByVerb.TryGetValue(extVerb, out IReadOnlySet<string>? validOwners))
                {
                    problems.Add(new ModuleDiagnostic(
                        "script.command-not-extensible",
                        $"extendCommand(\"{extVerb}\", ...) targets \"{extVerb}\", which is not an extensible built-in domain command. Extensible verbs: {Names(registry.ExtensibleVerbs.Order(StringComparer.Ordinal))}.",
                        manifest.Id,
                        manifest.Source.Location));
                }
                else if (extOwner is null && validOwners.Count > 1)
                {
                    problems.Add(new ModuleDiagnostic(
                        "script.command-extend-owner-required",
                        $"extendCommand(\"{extVerb}\", ...) is ambiguous because multiple domains own \"{extVerb}\" ({Names(validOwners.Order(StringComparer.Ordinal))}); pass {{ owner: \"<domain>\", ... }} to select which owner to extend.",
                        manifest.Id,
                        manifest.Source.Location));
                }
                else if (extOwner is not null && !validOwners.Contains(extOwner))
                {
                    problems.Add(new ModuleDiagnostic(
                        "script.command-extend-owner",
                        $"extendCommand(\"{extVerb}\", {{ owner: \"{extOwner}\", ... }}) names owner \"{extOwner}\", which does not own an extensible \"{extVerb}\" command. Valid owners for \"{extVerb}\": {Names(validOwners.Order(StringComparer.Ordinal))}.",
                        manifest.Id,
                        manifest.Source.Location));
                }
                else
                {
                    module.CommandExtensions.Add(extVerb);
                    IEnumerable<string> targetOwners = extOwner is not null ? [extOwner] : validOwners;
                    foreach (string concreteOwner in targetOwners)
                    {
                        (string, string) key = (extVerb, concreteOwner);
                        if (!extensionCandidates.TryGetValue(key, out List<(ModuleScriptsLoaded Module, string? RegisteredOwner)>? entries))
                        {
                            entries = [];
                            extensionCandidates[key] = entries;
                        }

                        // If the same module registered both a specific owner and a wildcard, prefer the specific owner for that concrete owner.
                        int existingIdx = entries.FindIndex(e => ReferenceEquals(e.Module, module));
                        if (existingIdx >= 0)
                        {
                            if (extOwner is not null)
                            {
                                entries[existingIdx] = (module, extOwner);
                            }
                        }
                        else
                        {
                            entries.Add((module, extOwner));
                        }
                    }
                }
            }

            for (int formIdx = 0; formIdx < handlers.CommandForms.Count; formIdx++)
            {
                CommandFormRegistration form = handlers.CommandForms[formIdx];
                if (!registry.ExtensibleVerbs.Contains(form.Verb))
                {
                    problems.Add(new ModuleDiagnostic(
                        "script.command-not-extensible",
                        $"addCommandForm(\"{form.Verb}\", ...) targets \"{form.Verb}\", which is not an extensible built-in domain command. Extensible verbs: {Names(registry.ExtensibleVerbs.Order(StringComparer.Ordinal))}.",
                        manifest.Id,
                        manifest.Source.Location));
                    continue;
                }

                List<string> targetGates = [];
                if (form.Gate is null)
                {
                    targetGates.Add("");
                }
                else if (form.Gate == "any")
                {
                    targetGates.Add("");
                    foreach (CommandGate gate in registry.Gates)
                    {
                        targetGates.Add(gate.Kind);
                    }
                }
                else if (!gatesById.TryGetValue(form.Gate, out CommandGate? gateDef))
                {
                    problems.Add(new ModuleDiagnostic(
                        "script.command-form-gate",
                        $"addCommandForm(\"{form.Verb}\", {{ gate: \"{form.Gate}\", ... }}) names unknown gate \"{form.Gate}\". Valid gates: {Names(gatesById.Keys.Order(StringComparer.Ordinal))} (or \"any\").",
                        manifest.Id,
                        manifest.Source.Location));
                    continue;
                }
                else if (!gateDef.Verbs.Contains(form.Verb))
                {
                    problems.Add(new ModuleDiagnostic(
                        "script.command-form-gate",
                        $"addCommandForm(\"{form.Verb}\", {{ gate: \"{form.Gate}\", ... }}) targets gate \"{form.Gate}\", which does not admit verb \"{form.Verb}\". Gate verbs: {Names(gateDef.Verbs.Order(StringComparer.Ordinal))}.",
                        manifest.Id,
                        manifest.Source.Location));
                    continue;
                }
                else
                {
                    targetGates.Add(form.Gate);
                }

                ScriptCommandFormInfo info = new(manifest.Id, form.Verb, form.Syntax, form.Description, form.Gate);
                module.CommandForms.Add(info);
                formCatalog.Add(info);
                foreach (string gateKey in targetGates)
                {
                    (string, string) key = (form.Verb, gateKey);
                    if (!formCandidates.TryGetValue(key, out List<(ModuleScriptsLoaded Module, int FormIndex)>? entries))
                    {
                        entries = [];
                        formCandidates[key] = entries;
                    }

                    entries.Add((module, formIdx));
                }
            }

            foreach (string scriptEvent in handlers.Events.Keys)
            {
                int colon = scriptEvent.IndexOf(':', StringComparison.Ordinal);
                if (colon > 0)
                {
                    string targetModule = scriptEvent[..colon];
                    string eventName = scriptEvent[(colon + 1)..];
                    bool isDeclaredModule = manifestsById.TryGetValue(targetModule, out ModuleManifest? targetManifest);
                    if (isDeclaredModule && visibleModules.Contains(targetModule))
                    {
                        ModuleScriptExports targetExports = targetManifest!.Scripts?.ExportsOrEmpty ?? ModuleScriptExports.Empty;
                        if (targetExports.Events.Any(ev => ev.Name == eventName))
                        {
                            module.ExportedEvents.Add(scriptEvent);
                        }
                        else
                        {
                            problems.Add(new ModuleDiagnostic(
                                "script.unknown-event",
                                $"The scripts handle exported event \"{scriptEvent}\", which module '{targetModule}' does not declare under scripts.exports.events. Declared events: {Names(targetExports.Events.Select(ev => ev.Name))}.",
                                manifest.Id,
                                manifest.Source.Location));
                        }
                    }
                    else if (targetModule == "signal")
                    {
                        problems.Add(new ModuleDiagnostic(
                            "script.signal-removed",
                            $"on(\"{scriptEvent}\", ...) listens for a signal, and signals are gone. Declare the event in the sending module's scripts.exports.events, send it with emitEvent(), and listen with on(\"<module>:<event>\", ...); see docs/migrations/signals-to-events.md.",
                            manifest.Id,
                            manifest.Source.Location));
                    }
                    else
                    {
                        problems.Add(new ModuleDiagnostic(
                            "script.event-visibility",
                            $"on(\"{scriptEvent}\", ...) subscribes to module '{targetModule}', which '{manifest.Id}' does not directly require. Add '{targetModule}' to requires in module.json.",
                            manifest.Id,
                            manifest.Source.Location));
                    }
                }
                else if (registry.EventPoints.All(registered => registered.Name != scriptEvent))
                {
                    problems.Add(new ModuleDiagnostic("script.unknown-event", $"The scripts handle event \"{scriptEvent}\", which no registered domain raises. Events: {Names(registry.EventPoints.Select(e => e.Name))} (or \"<module>:<event>\" for exported module events; `tales schema scripts`).", manifest.Id, manifest.Source.Location));
                }
                else
                {
                    module.Events.Add(scriptEvent);
                }
            }

            ModuleScriptExports declaredExports = declared.ExportsOrEmpty;
            HashSet<string> declaredQueries = declaredExports.Queries.Select(q => q.Name).ToHashSet(StringComparer.Ordinal);
            foreach (ScriptExportQuery query in declaredExports.Queries)
            {
                if (!handlers.ExportedQueries.ContainsKey(query.Name))
                {
                    problems.Add(new ModuleDiagnostic(
                        "script.missing-export",
                        $"Module '{manifest.Id}' declares exported query \"{query.Name}\" in module.json, but its scripts never register it with exportQuery(\"{query.Name}\", ...).",
                        manifest.Id,
                        manifest.ManifestPath,
                        $"$.scripts.exports.queries.{query.Name}"));
                }
                else
                {
                    module.ExportedQueries.Add(query.Name);
                }
            }

            foreach (string registeredQuery in handlers.ExportedQueries.Keys)
            {
                if (!declaredQueries.Contains(registeredQuery))
                {
                    problems.Add(new ModuleDiagnostic(
                        "script.undeclared-export",
                        $"The scripts register exportQuery(\"{registeredQuery}\", ...), which is not declared under scripts.exports.queries in module.json.",
                        manifest.Id,
                        manifest.Source.Location));
                }
            }

            HashSet<string> declaredActions = declaredExports.Actions.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
            foreach (ScriptExportAction action in declaredExports.Actions)
            {
                if (!handlers.ExportedActions.ContainsKey(action.Name))
                {
                    problems.Add(new ModuleDiagnostic(
                        "script.missing-export",
                        $"Module '{manifest.Id}' declares exported action \"{action.Name}\" in module.json, but its scripts never register it with exportAction(\"{action.Name}\", ...).",
                        manifest.Id,
                        manifest.ManifestPath,
                        $"$.scripts.exports.actions.{action.Name}"));
                }
                else
                {
                    module.ExportedActions.Add(action.Name);
                }
            }

            foreach (string registeredAction in handlers.ExportedActions.Keys)
            {
                if (!declaredActions.Contains(registeredAction))
                {
                    problems.Add(new ModuleDiagnostic(
                        "script.undeclared-export",
                        $"The scripts register exportAction(\"{registeredAction}\", ...), which is not declared under scripts.exports.actions in module.json.",
                        manifest.Id,
                        manifest.Source.Location));
                }
            }

            module.Timers.UnionWith(handlers.Timers.Keys);

            foreach (ScriptBehavior behavior in declared.BehaviorsOrEmpty)
            {
                if (!handlers.Behaviors.TryGetValue(behavior.Name, out BehaviorRegistration? registration))
                {
                    problems.Add(new ModuleDiagnostic(
                        "script.missing-behavior",
                        $"Module '{manifest.Id}' declares behavior \"{behavior.Name}\" in module.json, but its scripts never implement it with behavior(\"{behavior.Name}\", {{ start?, verb?, timers? }}).",
                        manifest.Id,
                        manifest.ManifestPath,
                        $"$.scripts.behaviors.{behavior.Name}"));
                }
                else if (registration.Start is not null && !behavior.Owners.Contains(ScriptBehavior.CharacterOwner))
                {
                    problems.Add(new ModuleDiagnostic(
                        "script.behavior-start",
                        $"Behavior \"{behavior.Name}\" has a start handler, which runs when a character is created with it, but its owners are {Names(behavior.Owners)}. Add \"{ScriptBehavior.CharacterOwner}\" to its owners, or remove start.",
                        manifest.Id,
                        manifest.ManifestPath,
                        $"$.scripts.behaviors.{behavior.Name}.owners"));
                }
                else
                {
                    module.Behaviors[behavior.Name] = new LoadedBehavior(
                        $"{manifest.Id}:{behavior.Name}",
                        behavior,
                        registration.Start is not null,
                        registration.Verb is not null,
                        registration.Timers.Keys.ToHashSet(StringComparer.Ordinal));
                }
            }

            foreach (string registeredBehavior in handlers.Behaviors.Keys)
            {
                if (declared.BehaviorsOrEmpty.All(behavior => behavior.Name != registeredBehavior))
                {
                    problems.Add(new ModuleDiagnostic(
                        "script.undeclared-behavior",
                        $"The scripts implement behavior(\"{registeredBehavior}\", ...), which is not declared under scripts.behaviors in module.json. Declare it there with its config and state: {ScriptBehavior.FormatDescription}.",
                        manifest.Id,
                        manifest.Source.Location));
                }
            }

            CheckSimulations(manifest, declared, handlers, registry, problems);

            HashSet<string> readableSlices = registry.Slices
                .Select(slice => slice.Key)
                .Where(key => key is not ("panels" or "views"))
                .ToHashSet(StringComparer.Ordinal);
            foreach ((string viewName, IReadOnlyList<string> reads) in handlers.ViewReads)
            {
                if (!ModuleScripts.IsFieldName(viewName))
                {
                    problems.Add(new ModuleDiagnostic(
                        "script.view-name",
                        $"project(\"{viewName}\", ...) needs a view name of lowercase letters, digits and underscores, starting with a letter, such as \"camp_shop\".",
                        manifest.Id,
                        manifest.Source.Location));
                    continue;
                }

                bool readsValid = true;
                List<string> dedupedReads = [];
                HashSet<string> seenReads = new(StringComparer.Ordinal);
                foreach (string sliceKey in reads)
                {
                    if (!readableSlices.Contains(sliceKey))
                    {
                        problems.Add(new ModuleDiagnostic(
                            "script.view-read",
                            $"project(\"{viewName}\", {{ reads: [\"{sliceKey}\"] }}) names '{sliceKey}', which is not a registered readable domain projection slice (Game-only projection fields and \"panels\"/\"views\" cannot be declared in reads). Registered slices: {Names(readableSlices.Order(StringComparer.Ordinal))}.",
                            manifest.Id,
                            manifest.Source.Location));
                        readsValid = false;
                    }
                    else if (seenReads.Add(sliceKey))
                    {
                        dedupedReads.Add(sliceKey);
                    }
                }

                if (readsValid)
                {
                    module.Views[viewName] = dedupedReads;
                    module.ViewOrder.Add(viewName);
                }
            }

            foreach (string verb in handlers.Commands.Keys)
            {
                string? taken = !IsVerb(verb) ? null
                    : registry.Commands.Any(command => command.Verb == verb) ? "a registered domain's command"
                    : hostVerbs?.Contains(verb) == true ? "one of the game's own commands"
                    : commandOwners.TryGetValue(verb, out string? owner) ? $"{owner}'s script command"
                    : null;
                if (!IsVerb(verb))
                {
                    problems.Add(new ModuleDiagnostic("script.command-verb", $"command(\"{verb}\", ...) needs a verb of lowercase letters, digits and hyphens, starting with a letter, such as \"brew\".", manifest.Id, manifest.Source.Location));
                }
                else if (taken is not null)
                {
                    problems.Add(new ModuleDiagnostic("script.command-taken", $"The scripts register command \"{verb}\", which is {taken} already. Give it another verb.", manifest.Id, manifest.Source.Location));
                }
                else
                {
                    commandOwners[verb] = manifest.Id;
                    module.Commands.Add(verb);
                    if (handlers.HiddenCommands.Contains(verb))
                    {
                        module.HiddenCommands.Add(verb);
                    }

                    if (handlers.ZeroCostCommands.Contains(verb))
                    {
                        module.ZeroCostCommands.Add(verb);
                    }

                    if (handlers.CommandHelp.TryGetValue(verb, out ScriptCommandInfo? help))
                    {
                        module.CommandHelp[verb] = help;
                    }
                }
            }

            loaded.Add(module);
        }

        Dictionary<string, List<ModuleScriptsLoaded>> hookChains = new(StringComparer.Ordinal);
        foreach ((string hook, List<ModuleScriptsLoaded> owners) in hookCandidates)
        {
            if (TryOrderByRequires(owners, transitiveRequires, out List<ModuleScriptsLoaded> ordered, out (string First, string Second)? unrelated))
            {
                hookChains[hook] = ordered;
            }
            else if (unrelated is (string first, string second))
            {
                ModuleManifest conflicting = manifestsById[second];
                problems.Add(new ModuleDiagnostic(
                    "script.hook-twice",
                    $"Hook \"{hook}\" is answered by both '{first}' and '{second}', which have no requires relationship to order them. Have one require the other (dependent runs first), or use an instance-scoped behavior.",
                    conflicting.Id,
                    conflicting.Source.Location));
            }
        }

        Dictionary<(string Verb, string Owner), List<(ModuleScriptsLoaded Module, string? RegisteredOwner)>> commandExtensions = [];
        HashSet<(string Verb, string First, string Second)> reportedExtConflicts = [];
        foreach (((string verb, string concreteOwner), List<(ModuleScriptsLoaded Module, string? RegisteredOwner)> entries) in extensionCandidates)
        {
            List<ModuleScriptsLoaded> distinctModules = entries.Select(e => e.Module).ToList();
            if (TryOrderByRequires(distinctModules, transitiveRequires, out List<ModuleScriptsLoaded> ordered, out (string First, string Second)? unrelated))
            {
                Dictionary<string, string?> regByMod = entries.ToDictionary(e => e.Module.Id, e => e.RegisteredOwner, StringComparer.Ordinal);
                commandExtensions[(verb, concreteOwner)] = ordered.Select(m => (m, regByMod[m.Id])).ToList();
            }
            else if (unrelated is (string first, string second) && reportedExtConflicts.Add((verb, first, second)))
            {
                ModuleManifest conflicting = manifestsById[second];
                problems.Add(new ModuleDiagnostic(
                    "script.command-extend-conflict",
                    $"Built-in verb \"{verb}\" (owner \"{concreteOwner}\") is extended by both '{first}' and '{second}', which have no requires relationship to order them. Have one require the other (dependent runs first), or scope each extension to a distinct owner.",
                    conflicting.Id,
                    conflicting.Source.Location));
            }
        }

        Dictionary<(string Verb, string GateKey), List<(ModuleScriptsLoaded Module, int FormIndex)>> commandForms = [];
        HashSet<(string Verb, string First, string Second)> reportedFormConflicts = [];
        foreach (((string verb, string gateKey), List<(ModuleScriptsLoaded Module, int FormIndex)> entries) in formCandidates)
        {
            List<ModuleScriptsLoaded> distinctModules = entries.Select(e => e.Module).DistinctBy(m => m.Id, StringComparer.Ordinal).ToList();
            if (TryOrderByRequires(distinctModules, transitiveRequires, out List<ModuleScriptsLoaded> ordered, out (string First, string Second)? unrelated))
            {
                List<(ModuleScriptsLoaded Module, int FormIndex)> orderedEntries = [];
                foreach (ModuleScriptsLoaded mod in ordered)
                {
                    foreach ((ModuleScriptsLoaded entryMod, int formIndex) in entries)
                    {
                        if (ReferenceEquals(entryMod, mod))
                        {
                            orderedEntries.Add((entryMod, formIndex));
                        }
                    }
                }

                commandForms[(verb, gateKey)] = orderedEntries;
            }
            else if (unrelated is (string first, string second) && reportedFormConflicts.Add((verb, first, second)))
            {
                ModuleManifest conflicting = manifestsById[second];
                problems.Add(new ModuleDiagnostic(
                    "script.command-form-conflict",
                    $"Built-in verb \"{verb}\" has command forms added by both '{first}' and '{second}', which have no requires relationship to order them. Have one require the other (dependent runs first).",
                    conflicting.Id,
                    conflicting.Source.Location));
            }
        }

        return new ScriptSet(loaded, hookChains, commandExtensions, commandForms, formCatalog, registry, BehaviorCatalog(modules));
    }

    private static Dictionary<string, HashSet<string>> ComputeTransitiveRequires(IReadOnlyList<ModuleManifest> modules)
    {
        Dictionary<string, IReadOnlyList<string>> direct = modules.ToDictionary(
            manifest => manifest.Id,
            manifest => (IReadOnlyList<string>)manifest.Requires.Select(req => req.Id).ToList(),
            StringComparer.Ordinal);

        Dictionary<string, HashSet<string>> closure = new(StringComparer.Ordinal);
        foreach (ModuleManifest manifest in modules)
        {
            HashSet<string> visited = new(StringComparer.Ordinal);
            Queue<string> queue = new();
            if (direct.TryGetValue(manifest.Id, out IReadOnlyList<string>? immediate))
            {
                foreach (string dep in immediate)
                {
                    if (visited.Add(dep))
                    {
                        queue.Enqueue(dep);
                    }
                }
            }

            while (queue.Count > 0)
            {
                string current = queue.Dequeue();
                if (direct.TryGetValue(current, out IReadOnlyList<string>? nextDeps))
                {
                    foreach (string dep in nextDeps)
                    {
                        if (visited.Add(dep))
                        {
                            queue.Enqueue(dep);
                        }
                    }
                }
            }

            closure[manifest.Id] = visited;
        }

        return closure;
    }

    private static bool TryOrderByRequires(
        List<ModuleScriptsLoaded> owners,
        Dictionary<string, HashSet<string>> transitiveRequires,
        out List<ModuleScriptsLoaded> ordered,
        out (string First, string Second)? unrelated)
    {
        for (int i = 0; i < owners.Count; i++)
        {
            for (int j = i + 1; j < owners.Count; j++)
            {
                string a = owners[i].Id;
                string b = owners[j].Id;
                bool aRequiresB = transitiveRequires.TryGetValue(a, out HashSet<string>? aDeps) && aDeps.Contains(b);
                bool bRequiresA = transitiveRequires.TryGetValue(b, out HashSet<string>? bDeps) && bDeps.Contains(a);
                if (!aRequiresB && !bRequiresA)
                {
                    ordered = [];
                    unrelated = (a, b);
                    return false;
                }
            }
        }

        ordered = [.. owners];
        ordered.Sort((left, right) =>
        {
            if (left.Id == right.Id)
            {
                return 0;
            }

            bool leftRequiresRight = transitiveRequires.TryGetValue(left.Id, out HashSet<string>? leftDeps) && leftDeps.Contains(right.Id);
            return leftRequiresRight ? -1 : 1;
        });
        unrelated = null;
        return true;
    }

    private static bool IsVerb(string verb) => verb.Length > 0 && verb[0] is >= 'a' and <= 'z' && verb.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');
}
