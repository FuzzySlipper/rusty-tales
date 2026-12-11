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

/// <summary>One clock step: its number since the game started and the game seconds it covers.</summary>
public readonly record struct ClockTick(long Step, decimal Seconds);

/// <summary>A domain's work in one phase of each clock step.</summary>
/// <param name="Name">Names the step in traces: <c>vault.interest</c>.</param>
public sealed record ClockStep(ClockPhase Phase, string Name, Action<DomainContext, ClockTick> Run);
