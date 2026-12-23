using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Sdk;

/// <summary>
/// What a domain's command, clock step, kind or projection slice works with:
/// the domain state of the running game, the loaded definitions, the dice for
/// this step and the facts it reports. A host passes its own subclass (the RPG passes one that also
/// carries the campaign), so domains written for that host can reach it.
/// </summary>
public class DomainContext(DomainState state, IDefinitionLookup definitions, DomainRegistry domains, DiceRoller? dice, List<PlayFact> facts, ScriptSet? scripts = null)
{
    private readonly List<PlayFact> _facts = facts;

    public DomainState State => state;

    /// <summary>The loaded module set's definitions.</summary>
    public IDefinitionLookup Definitions => definitions;

    /// <summary>The dice for this step, drawn from the step's own keyed scope.</summary>
    /// <exception cref="InvalidOperationException">The context is a projection, which never rolls.</exception>
    public DiceRoller Dice => dice ?? throw new InvalidOperationException("A projection reads state; it never rolls dice.");

    /// <summary>The dice for this step, or null in a read-only projection, view, or zero-cost context.</summary>
    public DiceRoller? DiceOrNull => dice;

    /// <summary>The dice for this step, or null in a projection, for a host's code that rolls only when it can.</summary>
    protected DiceRoller? DiceIfAny => dice;

    /// <summary>
    /// Returns a dice-free view of this context so read-only evaluations (such as <c>project()</c>
    /// views, exported queries, and zero-cost commands) can never draw dice even when invoked from
    /// a dice-bearing step (for example via <c>slice("views")</c>).
    /// </summary>
    public virtual DomainContext WithoutDice() =>
        dice is null ? this : new DomainContext(state, definitions, domains, null, _facts, scripts);

    /// <summary>
    /// Returns a dice-free view of this context backed by <paramref name="scratchFacts"/> so
    /// speculative read-only evaluations (such as <c>extendCommand</c> <c>decide</c> phases,
    /// hook <c>when</c> guards, and projection reads before commit) cannot leak diagnostics into
    /// the outer command's fact list unless the caller commits them.
    /// </summary>
    public virtual DomainContext DetachedReadOnly(List<PlayFact> scratchFacts) =>
        new(state, definitions, domains, null, scratchFacts, scripts);

    /// <summary>Gives scheduled work its own deterministic dice. Hosts with a campaign seed override this.</summary>
    public virtual DomainContext ForScheduledWork(string identity) => this;

    /// <summary>The facts reported so far in this step.</summary>
    public IReadOnlyList<PlayFact> Facts => _facts;

    /// <summary>The facts list itself, for a host passing it on to its own code.</summary>
    protected List<PlayFact> FactList => _facts;

    /// <summary>Reports a fact: transcripts, logs, audio and presentation read it.</summary>
    public void Emit(PlayFact fact) => _facts.Add(fact);

    /// <summary>The loaded modules' scripts, or null where the host runs none (a projection).</summary>
    public ScriptSet? Scripts => scripts;

    /// <summary>
    /// The module whose script <c>op(...)</c> is applying an operation now, or null when no script is;
    /// an operation that names definitions checks it against that module and its direct requirements.
    /// </summary>
    public string? OperatingModule { get; internal set; }

    /// <summary>
    /// Optional host callback invoked before a committed script <c>op(...)</c> runs; when it
    /// returns <see langword="true"/>, the host has queued the operation for ordered replay
    /// (for example across combat reaction interrupts) and <see cref="Scripts.ScriptSet"/> skips
    /// running it immediately.
    /// </summary>
    public Func<string, string, System.Text.Json.JsonElement, bool>? TryDeferScriptOperation { get; set; }

    /// <summary>Whether the host is currently paused at a test-harness <c>page_wait</c> boundary (#12202).</summary>
    public virtual bool IsPageWaitPaused => false;

    /// <summary>Defers remaining script effects/events to run in order when <c>continue</c> resumes past a <c>page_wait</c> pause (#12202).</summary>
    public virtual void DeferAfterPageWait(Action<DomainContext> continuation) => continuation(this);

    /// <summary>Executes a previously deferred script operation in its original module scope.</summary>
    public bool RunDeferredScriptOperation(string moduleId, string opName, System.Text.Json.JsonElement fields)
    {
        ScriptOperation? registered = domains.ScriptOperations.FirstOrDefault(candidate => candidate.Shape.Name == opName);
        if (registered is null)
        {
            Emit(new ScriptFailedFact(moduleId, $"op {opName}", $"op \"{opName}\" isn't a registered operation."));
            return false;
        }

        Emit(new ScriptOperationFact(moduleId, opName, fields.GetRawText()));
        string? outerModule = OperatingModule;
        OperatingModule = moduleId;
        try
        {
            registered.Apply(this, fields);
            return true;
        }
        catch (RustyTales.Kernel.Scripts.ScriptValueException mistaken)
        {
            Emit(new ScriptFailedFact(moduleId, $"op {opName}", mistaken.Message));
            return false;
        }
        catch (ScriptRefusedException refused)
        {
            Emit(new ScriptRefusedFact(moduleId, $"op {opName}", refused.Message));
            return false;
        }
        finally
        {
            OperatingModule = outerModule;
        }
    }

    /// <summary>The game time now, in milliseconds: when a script's <c>after(ms, ...)</c> counts from.</summary>
    public virtual long NowMs => 0;

    /// <summary>The calendar time now, in milliseconds since the game began: what groups are due by.</summary>
    public virtual long CalendarMs => 0;

    /// <summary>A calendar time as the game shows it.</summary>
    public virtual string CalendarText(long calendarMs) => $"{calendarMs} ms";

    /// <summary>The registered domains: ask a hook point or raise an event point through them.</summary>
    public DomainRegistry Domains => domains;

    /// <summary>Asks <paramref name="point"/> (see <see cref="DomainRegistry.TryAsk{TQuery, TAnswer}"/>), distinguishing an unclaimed pass from a claimed two-phase failure.</summary>
    public bool TryAsk<TQuery, TAnswer>(HookPoint<TQuery, TAnswer> point, TQuery query, out TAnswer? answer)
        where TAnswer : class
        where TQuery : notnull
        => domains.TryAsk(point, this, query, out answer);

    /// <summary>Asks <paramref name="point"/> (see <see cref="DomainRegistry.Ask{TQuery, TAnswer}"/>): a module's script, then C# hooks; null when nothing answers.</summary>
    public TAnswer? Ask<TQuery, TAnswer>(HookPoint<TQuery, TAnswer> point, TQuery query)
        where TAnswer : class
        where TQuery : notnull
        => domains.Ask(point, this, query);

    /// <summary>
    /// The IDs of the creatures the player commands, which the calls below take (in the RPG, the
    /// character IDs of the party's members in order); empty where the host has none.
    /// </summary>
    public virtual IReadOnlyList<string> Creatures() => [];

    /// <summary>
    /// Runs the ruleset operations of the <c>operations</c> definition <paramref name="operations"/>
    /// (module:id) on <paramref name="creature"/>: a creature the player commands, or a member of a
    /// body in the area by its ID (in the RPG's tactical areas, such as <c>rats.1</c>). They run as
    /// data runs them, and a creature they leave down falls as a blow would leave it. Returns why
    /// they can't run, or null when they ran.
    /// </summary>
    /// <exception cref="InvalidOperationException">The host gives domains no game to act on (a projection).</exception>
    public virtual string? RunOperations(string operations, string creature) => throw NoGame();

    /// <summary>
    /// Runs the event <paramref name="evt"/> (module:id) and the chain it starts, inside this
    /// step; while the game waits for the player (a menu, a choice), it is queued and runs once
    /// nothing waits. Returns why it can't run, or null when it ran or was queued.
    /// </summary>
    /// <exception cref="InvalidOperationException">The host gives domains no game to act on.</exception>
    public virtual string? RunEvent(string evt) => throw NoGame();

    /// <summary>
    /// Evaluates a ruleset expression as the campaign's own data would, reading the campaign
    /// and the area, and <c>self</c> as <paramref name="creature"/> when one is named.
    /// </summary>
    /// <exception cref="ExpressionException">The text doesn't parse or check, or names no creature here.</exception>
    /// <exception cref="InvalidOperationException">The host gives domains no game to act on.</exception>
    public virtual Value Evaluate(string expression, string? creature = null) => throw NoGame();

    /// <summary>
    /// Starts the timed action <paramref name="action"/> for <paramref name="actor"/> (a creature
    /// the player commands, or a body's member by ID) as the <c>act</c> command would, aimed at
    /// the body <paramref name="at"/> when given: the same readiness, costs, interrupts and hooks.
    /// Returns why it can't start, or null when it started.
    /// </summary>
    /// <exception cref="InvalidOperationException">The host gives domains no game to act on.</exception>
    public virtual string? StartAction(string actor, string action, string? at = null) => throw NoGame();

    private static InvalidOperationException NoGame() =>
        new("This host gives domains no game to act on; only a running game's commands, clock steps, hooks and handlers can.");

    /// <summary>Raises <paramref name="point"/> (see <see cref="DomainRegistry.Raise{TEvent}"/>): C# handlers, then modules' scripts.</summary>
    public void Raise<TEvent>(EventPoint<TEvent> point, TEvent raised)
        where TEvent : notnull
        => domains.Raise(point, this, raised);
}
