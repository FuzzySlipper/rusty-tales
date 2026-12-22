using RustyTales.Kernel.Definitions;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Sdk;

/// <summary>What one domain registers; <see cref="ITalesDomain.Register"/> fills it.</summary>
public sealed class DomainRegistration
{
    internal DomainRegistration(ITalesDomain domain)
    {
        Domain = domain;
    }

    public ITalesDomain Domain { get; }

    public IReadOnlyList<DefinitionType> Types => _types;

    public IReadOnlyList<DefinitionKind> Kinds => _kinds;

    public IReadOnlyList<DefinitionReadHook> ReadHooks => _readHooks;

    public IReadOnlyList<(string Rule, DefinitionSetCheck Check)> SetChecks => _setChecks;

    public IReadOnlyList<IStateSection> Sections => _sections;

    public IReadOnlyList<ICharacterCapability> CharacterCapabilities => _characterCapabilities;

    public IReadOnlyList<CharacterView> CharacterViews => _characterViews;

    /// <summary>The characters this domain owns, or null when another domain does.</summary>
    public ICharacterDirectory? Characters { get; private set; }

    public IReadOnlyList<ICommand> Commands => _commands;

    public IReadOnlyList<CommandGate> Gates => _gates;

    public IReadOnlyList<(string Kind, string Description)> Facts => _facts;

    public IReadOnlyList<ProjectionSlice> Slices => _slices;

    public IReadOnlyList<Sight> Sights => _sights;

    public IReadOnlyList<ClockStep> ClockSteps => _clockSteps;

    public IReadOnlyList<ClockJumpHandler> ClockJumpHandlers => _clockJumpHandlers;

    public IReadOnlyList<ClockWork> ClockWorkItems => _clockWorkItems;

    public IReadOnlyList<Simulations.Simulation> Simulations => _simulations;

    public IReadOnlyList<ClockPassageObserver> ClockPassageObservers => _clockPassageObservers;

    public IReadOnlyList<ClockActivityCheck> ClockActivityChecks => _clockActivityChecks;

    public IReadOnlyList<ClockHoldCheck> ClockHoldChecks => _clockHoldChecks;

    public IReadOnlyList<MovementStep> MovementSteps => _movementSteps;

    public IReadOnlyList<ScriptRoot> ScriptRoots => _scriptRoots;

    public IReadOnlyList<ScriptFunction> ScriptFunctions => _scriptFunctions;

    public IReadOnlyList<ScriptQuery> ScriptQueries => _scriptQueries;

    public IReadOnlyList<ScriptNamespaceQuery> ScriptNamespaceQueries => _scriptNamespaceQueries;

    public IReadOnlyList<ScriptOperation> ScriptOperations => _scriptOperations;

    public IReadOnlyList<DefinitionType> InlineOperations => _inlineOperations;

    public IReadOnlyList<DefinitionType> InlineEvents => _inlineEvents;


    public IReadOnlyList<IGeneratorStep> GeneratorSteps => _generatorSteps;

    public IReadOnlyList<SpatialWorld> Worlds => _worlds;

    public IReadOnlyList<RendererKind> RendererKinds => _rendererKinds;

    public IReadOnlyList<HookPoint> HookPoints => _hookPoints;

    public IReadOnlyList<Hook> Hooks => _hooks;

    public IReadOnlyList<EventPoint> EventPoints => _eventPoints;

    public IReadOnlyList<EventHandler> EventHandlers => _eventHandlers;

    public IReadOnlyList<Scripts.BehaviorOwner> BehaviorOwners => _behaviorOwners;

    public IReadOnlyList<IWorldTargetProvider> TargetProviders => _targetProviders;

    private readonly List<IWorldTargetProvider> _targetProviders = [];

    private readonly List<Scripts.BehaviorOwner> _behaviorOwners = [];

    private readonly List<EventPoint> _eventPoints = [];

    private readonly List<EventHandler> _eventHandlers = [];

    private readonly List<HookPoint> _hookPoints = [];

    private readonly List<Hook> _hooks = [];

    private readonly List<DefinitionType> _types = [];

    private readonly List<DefinitionKind> _kinds = [];

    private readonly List<DefinitionReadHook> _readHooks = [];

    private readonly List<(string Rule, DefinitionSetCheck Check)> _setChecks = [];

    private readonly List<IStateSection> _sections = [];

    private readonly List<ICharacterCapability> _characterCapabilities = [];

    private readonly List<CharacterView> _characterViews = [];

    private readonly List<ICommand> _commands = [];

    private readonly List<CommandGate> _gates = [];

    private readonly List<(string Kind, string Description)> _facts = [];

    private readonly List<ProjectionSlice> _slices = [];

    private readonly List<Sight> _sights = [];

    private readonly List<ClockStep> _clockSteps = [];

    private readonly List<ClockJumpHandler> _clockJumpHandlers = [];

    private readonly List<ClockWork> _clockWorkItems = [];

    private readonly List<Simulations.Simulation> _simulations = [];

    private readonly List<ClockPassageObserver> _clockPassageObservers = [];

    private readonly List<ClockActivityCheck> _clockActivityChecks = [];

    private readonly List<ClockHoldCheck> _clockHoldChecks = [];

    private readonly List<MovementStep> _movementSteps = [];

    private readonly List<ScriptRoot> _scriptRoots = [];

    private readonly List<ScriptFunction> _scriptFunctions = [];

    private readonly List<ScriptQuery> _scriptQueries = [];

    private readonly List<ScriptNamespaceQuery> _scriptNamespaceQueries = [];

    private readonly List<ScriptOperation> _scriptOperations = [];

    private readonly List<DefinitionType> _inlineOperations = [];

    private readonly List<DefinitionType> _inlineEvents = [];


    private readonly List<IGeneratorStep> _generatorSteps = [];

    private readonly List<SpatialWorld> _worlds = [];

    private readonly List<RendererKind> _rendererKinds = [];

    /// <summary>A top-level definition type modules may declare with <c>"type": name</c>.</summary>
    public void DefinitionType(DefinitionType type) => _types.Add(type);

    /// <summary>A kind of a kinded definition type, such as an <c>event</c> kind.</summary>
    public void Kind(DefinitionKind kind) => _kinds.Add(kind);

    /// <summary>A reader hook: a check on each definition of <paramref name="type"/> (and <paramref name="kind"/>, when given) once its fields read cleanly.</summary>
    public void ReadCheck(string type, string? kind, string rule, DefinitionReadCheck check) => _readHooks.Add(new DefinitionReadHook(type, kind, rule, check));

    /// <summary>An owner kind module behaviors attach to (<c>scripts.behaviors</c>): how scripts find an owner's attachments by key.</summary>
    public void BehaviorOwner(Scripts.BehaviorOwner owner) => _behaviorOwners.Add(owner);

    /// <summary>A domain-owned world target / entity-holder provider for addressing, spatial lookup, and containment.</summary>
    public void TargetProvider(IWorldTargetProvider provider) => _targetProviders.Add(provider);

    /// <summary>A check across the loaded module set, run after references resolve.</summary>
    public void SetCheck(string rule, DefinitionSetCheck check) => _setChecks.Add((rule, check));

    /// <summary>A versioned part of the saved game.</summary>
    public void StateSection(IStateSection section) => _sections.Add(section);

    /// <summary>A typed, versioned state capability that characters may have.</summary>
    public void CharacterCapability(ICharacterCapability capability) => _characterCapabilities.Add(capability);

    /// <summary>A part of a character scripts read as <c>character(id).&lt;view&gt;</c>. A <see cref="ICharacterCapability"/> gets its view without one.</summary>
    public void CharacterView(CharacterView view) => _characterViews.Add(view);

    /// <summary>Makes this domain the owner of the characters scripts look up by ID.</summary>
    public void CharacterDirectory(ICharacterDirectory characters) => Characters = characters;

    public void Command(ICommand command) => _commands.Add(command);

    /// <summary>A place the domain holds the player in until they leave.</summary>
    public void Gate(CommandGate gate) => _gates.Add(gate);

    /// <summary>A fact kind the domain emits, for <c>tales schema domains</c>.</summary>
    public void Fact(string kind, string description) => _facts.Add((kind, description));

    public void ProjectionSlice(ProjectionSlice slice) => _slices.Add(slice);

    /// <summary>What the domain adds to <c>look</c> and <c>inspect</c>.</summary>
    public void Sight(Sight sight) => _sights.Add(sight);

    public void ClockStep(ClockStep step) => _clockSteps.Add(step);

    /// <summary>An observer notified whenever the campaign clock jumps discretely (rest, wait, travel, training).</summary>
    public void ClockJump(ClockJumpHandler handler) => _clockJumpHandlers.Add(handler);

    /// <summary>Registers work that is due at an absolute simulation or calendar time.</summary>
    public void ClockWork(ClockWork work) => _clockWorkItems.Add(work);

    /// <summary>A simulation whose groups the clock wakes when they are due; its ID starts with the domain's, <c>domain:name</c>.</summary>
    public void Simulation(Simulations.Simulation simulation) => _simulations.Add(simulation);

    /// <summary>Registers state that follows the intervals between discrete deadlines.</summary>
    public void ClockPassage(ClockPassageObserver observer) => _clockPassageObservers.Add(observer);

    /// <summary>An active-time probe indicating when player motion/actions in this domain keep Superhot time advancing.</summary>
    public void ClockActivity(ClockActivityCheck check) => _clockActivityChecks.Add(check);

    /// <summary>A simulation clock hold probe indicating when this domain holds time (e.g. turn-based tactical pacing).</summary>
    public void ClockHold(ClockHoldCheck check) => _clockHoldChecks.Add(check);

    /// <summary>A phase-ordered movement consequence run when a move commits across grid, tactics, or continuous worlds.</summary>
    public void MovementStep(MovementStep step) => _movementSteps.Add(step);

    public void ScriptRoot(ScriptRoot root) => _scriptRoots.Add(root);

    public void ScriptFunction(ScriptFunction function) => _scriptFunctions.Add(function);

    /// <summary>A read-only query function scripts call to inspect structured game state.</summary>
    public void ScriptQuery(ScriptQuery query) => _scriptQueries.Add(query);

    /// <summary>Registers a read-only query scripts call as <c>&lt;namespace&gt;.&lt;name&gt;(...)</c> with schema-typed arguments.</summary>
    public void ScriptNamespaceQuery(ScriptNamespaceQuery query) => _scriptNamespaceQueries.Add(query);

    public void ScriptOperation(ScriptOperation operation) => _scriptOperations.Add(operation);

    /// <summary>An inline operation shape auto-projected into TypeScript's <c>InlineOp</c> union.</summary>
    public void InlineOperation(DefinitionType shape) => _inlineOperations.Add(shape);

    /// <summary>A built-in event shape auto-projected into TypeScript's <c>InlineEvent</c> union alongside registered <c>event</c> kinds.</summary>
    public void InlineEvent(DefinitionType shape) => _inlineEvents.Add(shape);

    public void GeneratorStep(IGeneratorStep step) => _generatorSteps.Add(step);

    /// <summary>
    /// The domain's spatial world. The built-in logical grid is the default; a
    /// baked domain that registers another replaces it, and two such domains
    /// in one build are an error.
    /// </summary>
    public void SpatialWorld(SpatialWorld world) => _worlds.Add(world);

    /// <summary>
    /// A renderer kind module data may name (an area's <c>renderer</c>, a
    /// model's <c>figure.kind</c>), so <c>tales module validate</c> and
    /// <c>tales schema renderers</c> know it without the Engine. The Game
    /// registers the renderer that draws it in its renderer registry.
    /// </summary>
    public void RendererKind(RendererKind kind) => _rendererKinds.Add(kind);

    /// <summary>A decision this domain asks others to make, a module's script or a C# hook (see <see cref="Sdk.HookPoint"/>).</summary>
    public void HookPoint(HookPoint point) => _hookPoints.Add(point);

    /// <summary>A C# answer to a hook point any domain declared: after a module's script, the last registered hook that answers decides.</summary>
    public void Hook<TQuery, TAnswer>(HookPoint<TQuery, TAnswer> point, string id, string description, Func<DomainContext, TQuery, TAnswer?> answer)
        where TAnswer : class
        => _hooks.Add(Sdk.Hook.For(point, id, description, answer));

    /// <summary>A moment this domain announces, to C# handlers and modules' scripts (see <see cref="Sdk.EventPoint"/>).</summary>
    public void EventPoint(EventPoint point) => _eventPoints.Add(point);

    /// <summary>A C# handler of an event point any domain declared; handlers run in registration order, before scripts.</summary>
    public void On<TEvent>(EventPoint<TEvent> point, string id, string description, Action<DomainContext, TEvent> handle)
        => _eventHandlers.Add(Sdk.EventHandler.For(point, id, description, handle));
}
