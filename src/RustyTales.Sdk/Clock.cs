namespace RustyTales.Sdk;

/// <summary>
/// The fixed phases of one clock step, run in this order. Domains subscribe
/// steps to phases; within a phase, steps run in registration order (domains
/// in the registry's order, then each domain's own order).
/// </summary>
public enum ClockPhase
{
    /// <summary>Commands and intents taken this step.</summary>
    Input,

    /// <summary>Non-player actors decide what to do.</summary>
    Ai,

    /// <summary>Chosen actions resolve.</summary>
    Actions,

    /// <summary>Everything that moves, moves.</summary>
    Movement,

    /// <summary>Ongoing effects tick: durations, damage over time, light.</summary>
    Effects,

    /// <summary>Triggers and events fire on the step's results.</summary>
    Events,
}

/// <summary>
/// One step of the game clock (<see cref="RustyTales.Kernel.Clock.KernelClock"/>).
/// </summary>
/// <param name="Step">The step's index since the game began, from 0. Its dice are keyed by it.</param>
/// <param name="StepMs">How long every step is, in milliseconds.</param>
/// <param name="Held">The continuous inputs held through this step (<c>hold forward</c>), by name.</param>
/// <param name="EndMsOverride">Actual clock <c>ElapsedMs</c> at the end of this step (including any prior discrete jumps).</param>
public readonly record struct ClockTick(long Step, int StepMs, IReadOnlySet<string> Held, long? EndMsOverride = null)
{
    /// <summary>The game time when this step ends.</summary>
    public long EndMs => EndMsOverride ?? ((Step + 1) * StepMs);

    /// <summary>Whether this step ends on a whole number of <paramref name="periodMs"/>: a beat that runs every <paramref name="periodMs"/> runs on it.</summary>
    public bool Ends(int periodMs) => periodMs > 0 && EndMs % periodMs == 0;
}

/// <summary>A domain's work in one phase of each clock step.</summary>
/// <param name="Name">Names the step in traces: <c>vault.interest</c>.</param>
public sealed record ClockStep(ClockPhase Phase, string Name, Action<DomainContext, ClockTick> Run);

/// <summary>
/// A discrete jump of the unified game clock (rest, multi-hour wait, travel, training)
/// delivered to clock-observing domains without running millions of fixed steps.
/// </summary>
public readonly record struct ClockJump(
    long FromMs,
    long ToMs,
    long DeltaGameMs,
    decimal DeltaDays,
    string Reason);

/// <summary>A domain's observer invoked whenever the campaign clock jumps discretely.</summary>
public sealed record ClockJumpHandler(string Name, Action<DomainContext, ClockJump> Run);

/// <summary>The clock a scheduled deadline is measured against.</summary>
public enum ClockTimeBasis
{
    /// <summary>Simulation milliseconds, used by script timers and tactical effects.</summary>
    Simulation,

    /// <summary>Calendar milliseconds, used by systemic conditions and calendar events.</summary>
    Calendar,
}

/// <summary>An absolute time at which a domain has work to do.</summary>
public readonly record struct ClockDeadline(ClockTimeBasis Basis, long AtMs);

/// <summary>
/// A domain's next scheduled work. The runner orders all deadlines together and calls
/// <see cref="Run"/> at the due instant, then asks again because the work may schedule more.
/// </summary>
/// <param name="Unfinished">Whether <see cref="Run"/> stopped partway through work that belongs together; it then runs again before anything else due.</param>
public sealed record ClockWork(string Name, ClockPhase Phase, Func<DomainContext, ClockDeadline?> Next, Action<DomainContext> Run, Func<DomainContext, bool>? Unfinished = null);

/// <summary>An interval reached by a discrete advance, in both clock bases.</summary>
public readonly record struct ClockPassage(long FromSimulationMs, long ToSimulationMs, long FromCalendarMs, long ToCalendarMs);

/// <summary>Updates a domain's continuously derived state as a discrete advance reaches each scheduled instant.</summary>
public sealed record ClockPassageObserver(string Name, Action<DomainContext, ClockPassage> Run);

/// <summary>
/// A domain's active-time probe for Superhot / active-time mode: returns <see langword="true"/>
/// while the player has an active motion, leap, animation, or timed action in progress so the
/// centralized clock keeps advancing until it completes.
/// </summary>
public sealed record ClockActivityCheck(string Name, Func<DomainContext, bool> IsActive);

/// <summary>
/// A domain's simulation-level clock hold probe: returns <see langword="true"/> when the domain
/// itself holds simulation time (for example, turn-based tactical pacing waiting on player orders).
/// </summary>
public sealed record ClockHoldCheck(string Name, Func<DomainContext, bool> IsHolding);
