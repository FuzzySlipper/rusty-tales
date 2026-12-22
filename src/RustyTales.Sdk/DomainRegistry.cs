using RustyTales.Kernel.Definitions;
using RustyTales.Sdk.Presentation;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Sdk;

/// <summary>
/// Every registered domain and what each registered, in registration order:
/// built-in domains first, then baked native module domains, each in the order
/// the build lists them. Made once per process (tests make their own); a
/// conflict (two domains claiming one type, verb form, section, step or
/// spatial world) fails at build.
/// </summary>
public sealed class DomainRegistry
{
    private DomainRegistry(IReadOnlyList<DomainRegistration> registrations, SpatialWorld? world)
    {
        Registrations = registrations;
        Domains = registrations.Select(registration => registration.Domain).ToList();
        DefinitionTypes = registrations.SelectMany(registration => registration.Types).ToList();
        Kinds = registrations.SelectMany(registration => registration.Kinds).ToList();
        ReadHooks = registrations.SelectMany(registration => registration.ReadHooks).ToList();
        SetChecks = registrations.SelectMany(registration => registration.SetChecks).ToList();
        Sections = registrations.SelectMany(registration => registration.Sections).ToList();
        CharacterCapabilities = registrations.SelectMany(registration => registration.CharacterCapabilities).ToList();
        Characters = registrations.Select(registration => registration.Characters).FirstOrDefault(characters => characters is not null);
        CharacterViews = Characters is ICharacterDirectory directory
            ? [.. registrations.SelectMany(registration => registration.CharacterViews), .. CharacterCapabilities.Select(capability => ViewOf(capability, directory))]
            : [];
        CommandEntries = registrations
            .SelectMany(registration => registration.Commands.Select(command => (registration.Domain.Id, command)))
            .ToList();
        Commands = CommandEntries.Select(entry => entry.Command).ToList();
        Dictionary<string, HashSet<string>> ownersByVerb = new(StringComparer.Ordinal);
        HashSet<string> allOwners = new(StringComparer.Ordinal);
        foreach ((string owner, ICommand command) in CommandEntries)
        {
            if (!command.Extensible)
            {
                continue;
            }

            if (!ownersByVerb.TryGetValue(command.Verb, out HashSet<string>? owners))
            {
                owners = new HashSet<string>(StringComparer.Ordinal);
                ownersByVerb[command.Verb] = owners;
            }

            owners.Add(owner);
            allOwners.Add(owner);
        }

        ExtensibleOwnersByVerb = ownersByVerb.ToDictionary(
            entry => entry.Key,
            entry => (IReadOnlySet<string>)entry.Value,
            StringComparer.Ordinal);
        ExtensibleOwners = allOwners;
        ExtensibleVerbs = ownersByVerb.Keys.ToHashSet(StringComparer.Ordinal);
        Gates = registrations.SelectMany(registration => registration.Gates).ToList();
        Slices = registrations.SelectMany(registration => registration.Slices).ToList();
        Sights = registrations.SelectMany(registration => registration.Sights).ToList();
        ClockSteps = Enum.GetValues<ClockPhase>()
            .SelectMany(phase => registrations.SelectMany(registration => registration.ClockSteps.Where(step => step.Phase == phase)))
            .ToList();
        MovementSteps = Enum.GetValues<MovementPhase>()
            .SelectMany(phase => registrations.SelectMany(registration => registration.MovementSteps.Where(step => step.Phase == phase)))
            .ToList();
        ClockJumpHandlers = registrations.SelectMany(registration => registration.ClockJumpHandlers).ToList();
        ClockWorkItems = Enum.GetValues<ClockPhase>()
            .SelectMany(phase => registrations.SelectMany(registration => registration.ClockWorkItems.Where(work => work.Phase == phase)))
            .ToList();
        Simulations = registrations.SelectMany(registration => registration.Simulations).ToList();
        ClockPassageObservers = registrations.SelectMany(registration => registration.ClockPassageObservers).ToList();
        ClockActivityChecks = registrations.SelectMany(registration => registration.ClockActivityChecks).ToList();
        ClockHoldChecks = registrations.SelectMany(registration => registration.ClockHoldChecks).ToList();
        ScriptRoots = registrations.SelectMany(registration => registration.ScriptRoots).ToList();
        ScriptFunctions = registrations.SelectMany(registration => registration.ScriptFunctions).ToList();
        ScriptQueries = registrations.SelectMany(registration => registration.ScriptQueries).ToList();
        ScriptNamespaceQueries = registrations.SelectMany(registration => registration.ScriptNamespaceQueries).ToList();
        ScriptOperations = registrations.SelectMany(registration => registration.ScriptOperations).ToList();
        InlineOperations = registrations.SelectMany(registration => registration.InlineOperations).ToList();
        InlineEvents = registrations.SelectMany(registration => registration.InlineEvents).ToList();
        GeneratorSteps = registrations.SelectMany(registration => registration.GeneratorSteps).ToList();
        RendererKinds = registrations.SelectMany(registration => registration.RendererKinds).ToList();
        HookPoints = registrations.SelectMany(registration => registration.HookPoints).ToList();
        Hooks = registrations.SelectMany(registration => registration.Hooks).ToList();
        EventPoints = registrations.SelectMany(registration => registration.EventPoints).ToList();
        EventHandlers = registrations.SelectMany(registration => registration.EventHandlers).ToList();
        BehaviorOwners = registrations.SelectMany(registration => registration.BehaviorOwners).ToList();
        TargetProviders = registrations.SelectMany(registration => registration.TargetProviders).ToList();
        Dictionary<string, IWorldTargetProvider> byPrefix = new(StringComparer.Ordinal);
        foreach (IWorldTargetProvider provider in TargetProviders)
        {
            foreach (string prefix in provider.Prefixes)
            {
                byPrefix[prefix] = provider;
            }
        }

        TargetProvidersByPrefix = byPrefix;
        World = world;
    }

    public IReadOnlyList<DomainRegistration> Registrations { get; }

    /// <summary>The owner kinds module behaviors attach to, by the domains that own them.</summary>
    public IReadOnlyList<BehaviorOwner> BehaviorOwners { get; }

    /// <summary>Every registered world target / entity-holder provider, in registration order.</summary>
    public IReadOnlyList<IWorldTargetProvider> TargetProviders { get; }

    /// <summary>Registered world target providers indexed by their canonical opaque place prefix.</summary>
    public IReadOnlyDictionary<string, IWorldTargetProvider> TargetProvidersByPrefix { get; }

    /// <summary>Whether <paramref name="place"/> begins with a registered target provider prefix.</summary>
    public bool HasTargetPrefix(string? place) =>
        WorldPlace.PrefixOf(place) is string prefix && TargetProvidersByPrefix.ContainsKey(prefix);

    /// <summary>Resolves an exact canonical opaque place key through its owning <see cref="IWorldTargetProvider"/>, or <see langword="null"/>.</summary>
    public WorldTarget? ResolveTarget(DomainContext context, string? place)
    {
        if (string.IsNullOrWhiteSpace(place))
        {
            return null;
        }

        string trimmed = place.Trim();
        return WorldPlace.PrefixOf(trimmed) is string prefix
            && TargetProvidersByPrefix.TryGetValue(prefix, out IWorldTargetProvider? provider)
            ? provider.Resolve(context, trimmed)
            : null;
    }

    /// <summary>Enumerates all live spatial targets in <paramref name="areaId"/> across every registered provider, deduplicated by canonical place.</summary>
    public IReadOnlyList<WorldTarget> EnumerateSpatialTargets(DomainContext context, string areaId)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<WorldTarget> results = [];
        foreach (IWorldTargetProvider provider in TargetProviders)
        {
            foreach (WorldTarget target in provider.EnumerateSpatial(context, areaId))
            {
                if (seen.Add(target.Place))
                {
                    results.Add(target);
                }
            }
        }

        return results;
    }

    /// <summary>Returns canonical places contained directly inside <paramref name="place"/> via its owning provider.</summary>
    public IEnumerable<string> EnumerateTargetChildren(DomainContext context, string place) =>
        WorldPlace.PrefixOf(place) is string prefix && TargetProvidersByPrefix.TryGetValue(prefix, out IWorldTargetProvider? provider)
            ? provider.EnumerateChildren(context, place)
            : [];

    /// <summary>Returns the direct container place holding <paramref name="place"/> via its owning provider.</summary>
    public string? ParentOfTarget(DomainContext context, string place) =>
        WorldPlace.PrefixOf(place) is string prefix && TargetProvidersByPrefix.TryGetValue(prefix, out IWorldTargetProvider? provider)
            ? provider.ParentOf(context, place)
            : null;

    /// <summary>Returns the holding creature/object place for <paramref name="place"/> via its owning provider.</summary>
    public string? HolderOfTarget(DomainContext context, string place) =>
        WorldPlace.PrefixOf(place) is string prefix && TargetProvidersByPrefix.TryGetValue(prefix, out IWorldTargetProvider? provider)
            ? provider.HolderOf(context, place)
            : null;

    /// <summary>Enumerates all persisted/live target places across every registered provider (for cross-area clock index rebuilds).</summary>
    public IEnumerable<string> EnumerateAllTargetPlaces(DomainContext context)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (IWorldTargetProvider provider in TargetProviders)
        {
            foreach (string place in provider.EnumerateAllPlaces(context))
            {
                if (seen.Add(place))
                {
                    yield return place;
                }
            }
        }
    }

    public IReadOnlyList<ITalesDomain> Domains { get; }

    public IReadOnlyList<DefinitionType> DefinitionTypes { get; }

    public IReadOnlyList<DefinitionKind> Kinds { get; }

    public IReadOnlyList<DefinitionReadHook> ReadHooks { get; }

    public IReadOnlyList<(string Rule, DefinitionSetCheck Check)> SetChecks { get; }

    public IReadOnlyList<IStateSection> Sections { get; }

    /// <summary>Character capability codecs supplied by domains, in registration order.</summary>
    public IReadOnlyList<ICharacterCapability> CharacterCapabilities { get; }

    /// <summary>The characters scripts look up by ID, or null when no domain owns any.</summary>
    public ICharacterDirectory? Characters { get; }

    /// <summary>What scripts read of a character besides the directory's own fields: registered views, then one for each capability.</summary>
    public IReadOnlyList<CharacterView> CharacterViews { get; }

    private static CharacterView ViewOf(ICharacterCapability capability, ICharacterDirectory characters)
    {
        ScriptArg Read(DomainContext context, string id, string field) =>
            characters.Capability(context, id, capability.Id) is { RecordFields: IReadOnlyList<(string Name, ScriptArg Value)> fields }
                ? fields.First(entry => entry.Name == field).Value
                : ScriptArg.Null;
        return new CharacterView(
            capability.Id,
            capability.ScriptView.Name,
            capability.ScriptView.Description,
            capability.ScriptView.Fields.Select(field => new CharacterField(field, (context, id) => Read(context, id, field.Name))).ToList(),
            (context, id) => characters.Capability(context, id, capability.Id) is not null);
    }

    public IReadOnlyList<ICommand> Commands { get; }

    /// <summary>Every registered command paired with its owning domain ID, in registration order.</summary>
    public IReadOnlyList<(string Owner, ICommand Command)> CommandEntries { get; }

    /// <summary>Built-in domain command verbs that allow two-phase script extensions and module-added command forms (<see cref="ICommand.Extensible"/>).</summary>
    public IReadOnlySet<string> ExtensibleVerbs { get; }

    /// <summary>For each extensible verb, the domain IDs owning an extensible <see cref="ICommand"/> for that verb.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> ExtensibleOwnersByVerb { get; }

    /// <summary>All domain IDs that own at least one extensible <see cref="ICommand"/>.</summary>
    public IReadOnlySet<string> ExtensibleOwners { get; }

    public IReadOnlyList<CommandGate> Gates { get; }

    public IReadOnlyList<ProjectionSlice> Slices { get; }

    /// <summary>What domains add to <c>look</c> and <c>inspect</c>, in registration order.</summary>
    public IReadOnlyList<Sight> Sights { get; }

    /// <summary>Every clock step, ordered by phase and then by registration.</summary>
    public IReadOnlyList<ClockStep> ClockSteps { get; }

    /// <summary>Every movement consequence step, ordered by phase and then by registration.</summary>
    public IReadOnlyList<MovementStep> MovementSteps { get; }

    /// <summary>Every discrete clock-jump observer, in registration order.</summary>
    public IReadOnlyList<ClockJumpHandler> ClockJumpHandlers { get; }

    /// <summary>Scheduled work in phase and domain registration order.</summary>
    public IReadOnlyList<ClockWork> ClockWorkItems { get; }

    /// <summary>Domains that update derived state between discrete deadlines.</summary>
    /// <summary>The simulations C# domains declare; modules declare theirs in <see cref="Scripts.ScriptSet"/>.</summary>
    public IReadOnlyList<Simulations.Simulation> Simulations { get; }

    public IReadOnlyList<ClockPassageObserver> ClockPassageObservers { get; }

    /// <summary>Every domain active-time probe, in registration order.</summary>
    public IReadOnlyList<ClockActivityCheck> ClockActivityChecks { get; }

    /// <summary>Every domain clock-hold probe, in registration order.</summary>
    public IReadOnlyList<ClockHoldCheck> ClockHoldChecks { get; }

    public IReadOnlyList<ScriptRoot> ScriptRoots { get; }

    public IReadOnlyList<ScriptFunction> ScriptFunctions { get; }

    public IReadOnlyList<ScriptQuery> ScriptQueries { get; }

    /// <summary>Read-only queries scripts call in a namespace, <c>world.cell(...)</c>, in registration order.</summary>
    public IReadOnlyList<ScriptNamespaceQuery> ScriptNamespaceQueries { get; }

    public IReadOnlyList<ScriptOperation> ScriptOperations { get; }

    public IReadOnlyList<DefinitionType> InlineOperations { get; }

    public IReadOnlyList<DefinitionType> InlineEvents { get; }

    public IReadOnlyList<IGeneratorStep> GeneratorSteps { get; }

    /// <summary>The renderer kinds domains declare, besides the host's own.</summary>
    public IReadOnlyList<RendererKind> RendererKinds { get; }

    /// <summary>The decisions domains leave to others, and the C# hooks that answer them, in registration order.</summary>
    public IReadOnlyList<HookPoint> HookPoints { get; }

    public IReadOnlyList<Hook> Hooks { get; }

    /// <summary>The moments domains announce, and the C# handlers of them, in registration order.</summary>
    public IReadOnlyList<EventPoint> EventPoints { get; }

    public IReadOnlyList<EventHandler> EventHandlers { get; }

    /// <summary>The spatial world the game runs on, or null when no domain registers one.</summary>
    public SpatialWorld? World { get; }

    /// <summary>Registers <paramref name="domains"/> in order.</summary>
    /// <param name="defaultWorld">The ID of the built-in spatial world, which another domain's world replaces.</param>
    /// <exception cref="InvalidOperationException">Two domains claim the same name, or more than one replaces the default world.</exception>
    public static DomainRegistry Build(IEnumerable<ITalesDomain> domains, string? defaultWorld = null)
    {
        List<DomainRegistration> registrations = [];
        foreach (ITalesDomain domain in domains)
        {
            if (registrations.Any(existing => existing.Domain.Id == domain.Id))
            {
                throw new InvalidOperationException($"Domain '{domain.Id}' is registered twice.");
            }

            DomainRegistration registration = new(domain);
            domain.Register(registration);
            registrations.Add(registration);
        }

        Unique(registrations, registration => registration.Types.Select(type => type.Name), "definition type");
        Unique(registrations, registration => registration.Kinds.Select(kind => $"{kind.OfType}/{kind.Shape.Name}"), "definition kind");
        Unique(registrations, registration => registration.Sections.Select(section => section.Id), "state section");
        Unique(registrations, registration => registration.CharacterCapabilities.Select(capability => capability.Id), "character capability");
        Unique(registrations, registration => registration.CharacterCapabilities.Select(capability => capability.Id)
            .Concat(registration.CharacterViews.Select(view => view.Id))
            .Concat(registration.Characters?.Fields.Select(field => field.Shape.Name) ?? []), "character field");
        Unique(registrations, registration => registration.Characters is null ? [] : ["characters"], "character directory");
        foreach (ICharacterCapability capability in registrations.SelectMany(registration => registration.CharacterCapabilities))
        {
            if (capability.Shape.Name != capability.Id)
            {
                // Schema and saved slots must describe the same capability.
                throw new InvalidOperationException($"Character capability '{capability.Id}' has shape '{capability.Shape.Name}'; the shape must use the capability ID.");
            }
        }
        Unique(registrations, registration => registration.Slices.Select(slice => slice.Key), "projection slice");
        Unique(registrations, registration => registration.Sights.Select(sight => sight.Id), "sight");
        Unique(registrations, registration => registration.GeneratorSteps.Select(step => step.Shape.Name), "generator step");
        Unique(registrations, registration => registration.ScriptRoots.Select(root => root.Name), "script root");
        Unique(registrations, registration => registration.ScriptFunctions.Select(function => function.Name).Concat(registration.ScriptQueries.Select(query => query.Name)), "script function/query");
        Unique(registrations, registration => registration.ScriptNamespaceQueries.Select(query => query.QualifiedName), "script namespace query");
        foreach (string clash in registrations.SelectMany(registration => registration.ScriptNamespaceQueries.Select(query => query.Namespace))
            .Intersect(registrations.SelectMany(registration => registration.ScriptFunctions.Select(function => function.Name).Concat(registration.ScriptQueries.Select(query => query.Name)))))
        {
            throw new InvalidOperationException($"'{clash}' is both a script function/query and a script query namespace.");
        }

        Unique(registrations, registration => registration.ScriptOperations.Select(operation => operation.Shape.Name), "script operation");
        Unique(registrations, registration => registration.Gates.Select(gate => gate.Kind), "gate");
        Unique(registrations, registration => registration.Worlds.Select(world => world.Id), "spatial world");
        Unique(registrations, registration => registration.HookPoints.Select(point => point.Name), "hook point");
        Unique(registrations, registration => registration.Hooks.Select(hook => hook.Id), "hook");
        foreach (Hook hook in registrations.SelectMany(registration => registration.Hooks))
        {
            if (!registrations.Any(registration => registration.HookPoints.Contains(hook.Point)))
            {
                throw new InvalidOperationException($"Hook '{hook.Id}' answers '{hook.Point.Name}', which no registered domain declares.");
            }
        }

        Unique(registrations, registration => registration.EventPoints.Select(point => point.Name), "event point");
        foreach (IGrouping<string, ScriptRecord> named in ScriptDeclarations.Records(
            registrations.SelectMany(registration => registration.HookPoints),
            registrations.SelectMany(registration => registration.EventPoints),
            registrations.SelectMany(registration => registration.ScriptQueries),
            registrations.SelectMany(registration => registration.ScriptNamespaceQueries),
            registrations.SelectMany(registration => registration.CharacterViews.SelectMany(view => view.Fields).Concat(registration.Characters?.Fields ?? []).Select(field => field.Shape)))
            .GroupBy(record => record.Name).Where(group => group.Count() > 1))
        {
            throw new InvalidOperationException($"Two different script records are called '{named.Key}'; a record's name is its TypeScript interface, so share one declaration or rename one.");
        }

        Unique(registrations, registration => registration.EventHandlers.Select(handler => handler.Id), "event handler");
        foreach (EventHandler handler in registrations.SelectMany(registration => registration.EventHandlers))
        {
            if (!registrations.Any(registration => registration.EventPoints.Contains(handler.Point)))
            {
                throw new InvalidOperationException($"Event handler '{handler.Id}' handles '{handler.Point.Name}', which no registered domain declares.");
            }
        }

        Unique(registrations, registration => registration.RendererKinds.Select(kind => $"{kind.Subject.ToString().ToLowerInvariant()} renderer {kind.Name}"), "renderer kind");
        Unique(registrations, registration => registration.Simulations.Select(simulation => simulation.Id), "simulation");
        Unique(registrations, registration => registration.MovementSteps.Select(step => step.Name), "movement step");
        Unique(registrations, registration => registration.TargetProviders.Select(provider => provider.Id), "target provider");
        Unique(registrations, registration => registration.TargetProviders.SelectMany(provider => provider.Prefixes), "target place prefix");

        List<SpatialWorld> replacing = registrations.SelectMany(registration => registration.Worlds).Where(world => world.Id != defaultWorld).ToList();
        if (replacing.Count > 1)
        {
            throw new InvalidOperationException($"Spatial worlds {string.Join(" and ", replacing.Select(world => $"'{world.Id}'"))} both replace the default; one build runs one world.");
        }

        SpatialWorld? world = replacing.FirstOrDefault()
            ?? registrations.SelectMany(registration => registration.Worlds).FirstOrDefault();
        return new DomainRegistry(registrations, world);
    }

    /// <summary>
    /// Asks <paramref name="point"/>, in this order until one answers: the
    /// loaded modules' scripts in dependent-first <c>requires</c> order
    /// (<paramref name="context"/>'s scripts), then the C# hooks registered for
    /// it, the last registered first (a baked module's hook before the owner's
    /// data rule). Returns <see langword="true"/> when a handler claimed the
    /// invocation (either producing a typed <paramref name="answer"/> or failing
    /// inside an accepted two-phase hook's <c>run</c>, in which case
    /// <paramref name="answer"/> is <see langword="null"/> and the caller must not
    /// invoke a built-in RNG fallback on a mutated dice stream). Returns
    /// <see langword="false"/> when every handler passed cleanly with no effects
    /// or draws.
    /// </summary>
    public bool TryAsk<TQuery, TAnswer>(HookPoint<TQuery, TAnswer> point, DomainContext context, TQuery query, out TAnswer? answer)
        where TAnswer : class
        where TQuery : notnull
    {
        if (context.Scripts is ScriptSet scripts && scripts.Answer(context, point, query, out object? scripted))
        {
            answer = scripted as TAnswer;
            return true;
        }

        for (int index = Hooks.Count - 1; index >= 0; index--)
        {
            if (Hooks[index].Point == point && Hooks[index].Answer(context, query) is TAnswer hookAnswer)
            {
                answer = hookAnswer;
                return true;
            }
        }

        answer = null;
        return false;
    }

    /// <summary>
    /// Asks the read-only <paramref name="point"/> (see <see cref="TryAsk{TQuery, TAnswer}"/>), returning
    /// the typed answer when a handler produced one, or <see langword="null"/> when nothing
    /// answered or a script failed. Nothing was changed or rolled either way, so the asker's own rule may
    /// decide. A point whose handlers may act needs <see cref="TryAsk{TQuery, TAnswer}"/>, whose
    /// asker must say what a failed handler leads to.
    /// </summary>
    public TAnswer? Ask<TQuery, TAnswer>(HookPoint<TQuery, TAnswer> point, DomainContext context, TQuery query)
        where TAnswer : class
        where TQuery : notnull
    {
        if (!point.ReadOnly)
        {
            throw new InvalidOperationException($"Hook point {point.Name} isn't read-only: its script may act or roll and then fail, so ask it with TryAsk and handle a claimed question with no answer.");
        }

        return TryAsk(point, context, query, out TAnswer? answer) ? answer : null;
    }

    /// <summary>
    /// Whether a loaded module's script or a C# hook answers <paramref name="point"/>:
    /// a domain that keeps its own rule in code may skip building the query when nothing would read it.
    /// </summary>
    public bool Answered(HookPoint point, ScriptSet? scripts) => scripts?.Answers(point) == true || Hooks.Any(hook => hook.Point == point);

    /// <summary>
    /// Raises <paramref name="point"/>: every C# handler registered for it, in
    /// registration order, then every loaded module's script handler, in load
    /// order. A failing script reports <c>script_failed</c> and applies nothing;
    /// the others still run.
    /// </summary>
    /// <summary>Whether any native domain or loaded script listens to <paramref name="point"/>.</summary>
    public bool HasEventListeners(EventPoint point, Scripts.ScriptSet? scripts = null) =>
        EventHandlers.Any(handler => handler.Point == point) || (scripts?.Listens(point) == true);

    /// <summary>Whether any native domain or loaded script answers <paramref name="point"/>.</summary>
    public bool HasHookHandlers(HookPoint point, Scripts.ScriptSet? scripts = null) =>
        Hooks.Any(hook => hook.Point == point) || (scripts?.Answers(point) == true);

    public void Raise<TEvent>(EventPoint<TEvent> point, DomainContext context, TEvent raised)
        where TEvent : notnull
    {
        foreach (EventHandler handler in EventHandlers)
        {
            if (handler.Point == point)
            {
                handler.Handle(context, raised);
            }
        }

        context.Scripts?.Raise(context, point, point.FieldsForScript(raised));
    }

    public DefinitionType? FindType(string name) => DefinitionTypes.FirstOrDefault(type => type.Name == name);

    /// <summary>The registered kinds of <paramref name="ofType"/>, in order.</summary>
    public IEnumerable<DefinitionKind> KindsOf(string ofType) => Kinds.Where(kind => kind.OfType == ofType);

    public DefinitionKind? FindKind(string ofType, string name) => Kinds.FirstOrDefault(kind => kind.OfType == ofType && kind.Shape.Name == name);

    public IGeneratorStep? FindStep(string name) => GeneratorSteps.FirstOrDefault(step => step.Shape.Name == name);

    /// <summary>The domain that registered <paramref name="section"/>.</summary>
    public ITalesDomain OwnerOf(IStateSection section) => Registrations.First(registration => registration.Sections.Contains(section)).Domain;

    /// <summary>The gate that is open in <paramref name="state"/>, with the definition that opened it.</summary>
    public (CommandGate Gate, IDefinition Opened)? OpenGate(DomainState state)
    {
        foreach (CommandGate gate in Gates)
        {
            if (gate.Open(state) is IDefinition opened)
            {
                return (gate, opened);
            }
        }

        return null;
    }

    /// <summary>
    /// Runs the first registered command whose syntax the words match, else the
    /// loaded module script command with their verb: true when one did (it ran
    /// or refused), false when none did and the host's own commands should take them.
    /// </summary>
    public bool TryRun(IReadOnlyList<string> words, DomainContext context) => TryRun(words, context, out _);

    /// <summary>
    /// Runs the first registered command whose syntax the words match (passing its owning domain ID
    /// to any matching <c>extendCommand</c> handlers), else any module-added <c>addCommandForm</c>
    /// handler for the verb permitted by the active <see cref="CommandGate"/>, else the loaded module
    /// script <c>command(...)</c> with their verb. Sets <paramref name="costsTime"/> to
    /// <see langword="false"/> for pure inspection/meta commands and non-mutating script commands.
    /// </summary>
    public bool TryRun(IReadOnlyList<string> words, DomainContext context, out bool costsTime)
    {
        costsTime = false;
        if (words.Count == 0)
        {
            return false;
        }

        string verb = words[0].ToLowerInvariant();
        foreach ((string owner, ICommand command) in CommandEntries)
        {
            if (command.Verb != verb || !command.Matches(words, context))
            {
                continue;
            }

            if (command.Extensible
                && context.Scripts is ScriptSet extensions
                && extensions.TryRunCommandExtension(words, owner, context, out bool extensionCostsTime))
            {
                costsTime = extensionCostsTime;
                return true;
            }

            if (command.TryRun(words, context))
            {
                costsTime = command.CostsTime(words);
                return true;
            }
        }

        CommandGate? openGate = Gates.FirstOrDefault(gate => gate.Open(context.State) is not null);
        if ((openGate is null || openGate.Verbs.Contains(verb))
            && context.Scripts is ScriptSet formScripts
            && formScripts.TryRunCommandForm(words, openGate?.Kind, context, out bool formCostsTime))
        {
            costsTime = formCostsTime;
            return true;
        }

        if (openGate is null
            && context.Scripts is ScriptSet scripts
            && scripts.TryRunCommand(words, context, out bool mutated))
        {
            costsTime = mutated;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Runs every registered <see cref="MovementStep"/> in phase and registration order for
    /// <paramref name="move"/>. Stops immediately when a step returns <see cref="MovementOutcome.Stop"/>
    /// or <paramref name="isInterrupted"/> reports that relocation, blocking input/combat, or end occurred.
    /// </summary>
    public bool RunMovementSteps(
        DomainContext context,
        CommittedMovement move,
        Func<MovementPhase, CommittedMovement, bool>? isInterrupted = null)
    {
        foreach (MovementStep step in MovementSteps)
        {
            MovementOutcome outcome = step.Run(context, move);
            if (outcome == MovementOutcome.Stop || (isInterrupted is not null && isInterrupted(step.Phase, move)))
            {
                move.Interrupted = true;
                return false;
            }
        }

        return true;
    }

    private static void Unique(List<DomainRegistration> registrations, Func<DomainRegistration, IEnumerable<string>> names, string what)
    {
        Dictionary<string, string> seen = new(StringComparer.Ordinal);
        foreach (DomainRegistration registration in registrations)
        {
            foreach (string name in names(registration))
            {
                if (seen.TryGetValue(name, out string? first))
                {
                    throw new InvalidOperationException($"Domains '{first}' and '{registration.Domain.Id}' both register the {what} '{name}'.");
                }

                seen[name] = registration.Domain.Id;
            }
        }
    }
}
