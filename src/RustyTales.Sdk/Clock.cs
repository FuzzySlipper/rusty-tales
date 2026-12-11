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
public readonly record struct ClockTick(long Step, int StepMs, IReadOnlySet<string> Held)
{
    /// <summary>The game time when this step ends.</summary>
    public long EndMs => (Step + 1) * StepMs;

    /// <summary>Whether this step ends on a whole number of <paramref name="periodMs"/>: a beat that runs every <paramref name="periodMs"/> runs on it.</summary>
    public bool Ends(int periodMs) => periodMs > 0 && EndMs % periodMs == 0;
}

/// <summary>A domain's work in one phase of each clock step.</summary>
/// <param name="Name">Names the step in traces: <c>vault.interest</c>.</param>
public sealed record ClockStep(ClockPhase Phase, string Name, Action<DomainContext, ClockTick> Run);
