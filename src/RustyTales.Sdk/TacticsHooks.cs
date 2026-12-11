namespace RustyTales.Sdk;

/// <summary>
/// The decisions the real-time tactics domain leaves to hooks. Its own data
/// rules (an action's <c>interruptible</c> phases and <c>interrupts</c>, its
/// <c>follow_ups</c>) answer them last; a native module domain or a script
/// registered after it decides first.
/// </summary>
public static class TacticsHooks
{
    /// <summary>Whether an actor's action in progress is cut short.</summary>
    public static HookPoint<InterruptQuery, InterruptAnswer> Interrupt { get; } = new(
        "tactics.interrupt",
        "Whether an actor's action in progress is cut short: by another action the actor starts, a knockback, an interrupt event or an order. The query carries the data rule's verdict.");

    /// <summary>Which follow-up action an actor starts on its own when an action ends.</summary>
    public static HookPoint<FollowUpQuery, FollowUpAnswer> FollowUp { get; } = new(
        "tactics.follow_up",
        "Which action an actor starts on its own when one ends (a reload after a shot, sheathing a blade): one of the follow-ups that are ready, or none.");
}

/// <summary>
/// Whether <paramref name="Actor"/>'s <paramref name="Action"/>, in <paramref name="Phase"/>
/// (windup, commit, effect or recovery) since <paramref name="PhaseStartMs"/>, is cut short.
/// </summary>
/// <param name="Body">The body the actor belongs to (for a party member, the party body).</param>
/// <param name="Actor">The actor: a party member's name, or the body's ID.</param>
/// <param name="Cause"><c>action</c> (the actor starts <paramref name="By"/>), <c>knockback</c>, <c>event</c> (<paramref name="By"/> is the event) or <c>order</c>.</param>
/// <param name="ByData">The data rule's verdict: the phase is one the action lists as interruptible and, for an action, the new action lists this one in its interrupts.</param>
public sealed record InterruptQuery(string Area, string Body, string Actor, string Action, string Phase, long PhaseStartMs, long NowMs, string Cause, string? By, bool ByData);

public sealed record InterruptAnswer(bool Interrupt);

/// <summary>
/// <paramref name="Actor"/> finished <paramref name="Action"/> at <paramref name="NowMs"/>;
/// <paramref name="Ready"/> are its follow-ups whose conditions hold and that the actor
/// may start now, in the order the action lists them.
/// </summary>
public sealed record FollowUpQuery(string Area, string Body, string Actor, string Action, long NowMs, IReadOnlyList<string> Ready);

/// <summary>The follow-up to start (one of the ready ones), or null for none.</summary>
public sealed record FollowUpAnswer(string? Action);
