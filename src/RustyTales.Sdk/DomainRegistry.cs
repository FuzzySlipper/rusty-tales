using RustyTales.Kernel.Definitions;
using RustyTales.Sdk.Presentation;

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
        Commands = registrations.SelectMany(registration => registration.Commands).ToList();
        Gates = registrations.SelectMany(registration => registration.Gates).ToList();
        Slices = registrations.SelectMany(registration => registration.Slices).ToList();
        ClockSteps = Enum.GetValues<ClockPhase>()
            .SelectMany(phase => registrations.SelectMany(registration => registration.ClockSteps.Where(step => step.Phase == phase)))
            .ToList();
        ScriptRoots = registrations.SelectMany(registration => registration.ScriptRoots).ToList();
        ScriptFunctions = registrations.SelectMany(registration => registration.ScriptFunctions).ToList();
        ScriptOperations = registrations.SelectMany(registration => registration.ScriptOperations).ToList();
        ScriptEvents = registrations.SelectMany(registration => registration.ScriptEvents).ToList();
        ScriptHooks = registrations.SelectMany(registration => registration.ScriptHooks).ToList();
        GeneratorSteps = registrations.SelectMany(registration => registration.GeneratorSteps).ToList();
        RendererKinds = registrations.SelectMany(registration => registration.RendererKinds).ToList();
        HookPoints = registrations.SelectMany(registration => registration.HookPoints).ToList();
        Hooks = registrations.SelectMany(registration => registration.Hooks).ToList();
        World = world;
    }

    public IReadOnlyList<DomainRegistration> Registrations { get; }

    public IReadOnlyList<ITalesDomain> Domains { get; }

    public IReadOnlyList<DefinitionType> DefinitionTypes { get; }

    public IReadOnlyList<DefinitionKind> Kinds { get; }

    public IReadOnlyList<DefinitionReadHook> ReadHooks { get; }

    public IReadOnlyList<(string Rule, DefinitionSetCheck Check)> SetChecks { get; }

    public IReadOnlyList<IStateSection> Sections { get; }

    public IReadOnlyList<ICommand> Commands { get; }

    public IReadOnlyList<CommandGate> Gates { get; }

    public IReadOnlyList<ProjectionSlice> Slices { get; }

    /// <summary>Every clock step, ordered by phase and then by registration.</summary>
    public IReadOnlyList<ClockStep> ClockSteps { get; }

    public IReadOnlyList<ScriptRoot> ScriptRoots { get; }

    public IReadOnlyList<ScriptFunction> ScriptFunctions { get; }

    public IReadOnlyList<ScriptOperation> ScriptOperations { get; }

    public IReadOnlyList<ScriptEvent> ScriptEvents { get; }

    public IReadOnlyList<ScriptHook> ScriptHooks { get; }

    public IReadOnlyList<IGeneratorStep> GeneratorSteps { get; }

    /// <summary>The renderer kinds domains declare, besides the host's own.</summary>
    public IReadOnlyList<RendererKind> RendererKinds { get; }

    /// <summary>The decisions domains leave to hooks, and the hooks that answer them, in registration order.</summary>
    public IReadOnlyList<HookPoint> HookPoints { get; }

    public IReadOnlyList<Hook> Hooks { get; }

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
        Unique(registrations, registration => registration.Slices.Select(slice => slice.Key), "projection slice");
        Unique(registrations, registration => registration.GeneratorSteps.Select(step => step.Shape.Name), "generator step");
        Unique(registrations, registration => registration.ScriptRoots.Select(root => root.Name), "script root");
        Unique(registrations, registration => registration.ScriptFunctions.Select(function => function.Name), "script function");
        Unique(registrations, registration => registration.ScriptOperations.Select(operation => operation.Shape.Name), "script operation");
        Unique(registrations, registration => registration.ScriptEvents.Select(scriptEvent => scriptEvent.Name), "script event");
        Unique(registrations, registration => registration.ScriptHooks.Select(hook => hook.Name), "script hook");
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

        Unique(registrations, registration => registration.RendererKinds.Select(kind => $"{kind.Subject.ToString().ToLowerInvariant()} renderer {kind.Name}"), "renderer kind");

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
    /// Asks <paramref name="point"/>: the hooks registered for it, the last
    /// registered first (a baked module's hook before the built-in data rule),
    /// until one answers; null when none does.
    /// </summary>
    public TAnswer? Ask<TQuery, TAnswer>(HookPoint<TQuery, TAnswer> point, DomainContext context, TQuery query)
        where TAnswer : class
        where TQuery : notnull
    {
        for (int index = Hooks.Count - 1; index >= 0; index--)
        {
            if (Hooks[index].Point == point && Hooks[index].Answer(context, query) is TAnswer answer)
            {
                return answer;
            }
        }

        return null;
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
    /// Runs the first registered command whose syntax the words match: true
    /// when one did (it ran or refused), false when none did and the host's own
    /// commands should take them.
    /// </summary>
    public bool TryRun(IReadOnlyList<string> words, DomainContext context)
    {
        if (words.Count == 0)
        {
            return false;
        }

        string verb = words[0].ToLowerInvariant();
        foreach (ICommand command in Commands)
        {
            if (command.Verb == verb && command.TryRun(words, context))
            {
                return true;
            }
        }

        return false;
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
