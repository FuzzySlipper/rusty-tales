using RustyTales.Kernel.Expressions;

namespace RustyTales.Sdk;

/// <summary>
/// The decisions the real-time tactics domain leaves to hooks. A module's
/// script answers first, then C# hooks, the last registered first, and the
/// domain's own data rules (an action's <c>interruptible</c> phases and
/// <c>interrupts</c>, its <c>follow_ups</c>), registered first, answer last.
/// </summary>
public static class TacticsHooks
{
    /// <summary>Whether an actor's action in progress is cut short.</summary>
    /// <remarks>Read-only: starting an action and reporting readiness both ask it, and they must agree.</remarks>
    public static HookPoint<InterruptQuery, InterruptAnswer> Interrupt { get; } = new(
        "tactics.interrupt",
        "Whether an actor's action in progress is cut short: by another action the actor starts, a knockback, an interrupt event or an order. The query carries the data rule's verdict.",
        [
            new("area", ExprType.Text, "The area (module:id).", "area"),
            new("body", ExprType.Text, "The body the actor belongs to (for a party member, the party body)."),
            new("actor", ExprType.Text, "The actor: a party member's name, or the body's ID."),
            new("action", ExprType.Text, "The running action (module:id).", "timed_action"),
            new("phase", ExprType.Text, "Its phase: windup, commit, effect or recovery."),
            new("phase_start_ms", ExprType.Number, "When the phase began, in game milliseconds."),
            new("now_ms", ExprType.Number, "The game time now, in milliseconds."),
            new("cause", ExprType.Text, "action (the actor starts `by`), knockback, event (`by` is the event) or order."),
            new("by", ExprType.Text, "The action or event that would cut it short (empty for a knockback or an order)."),
            new("by_data", ExprType.Boolean, "The data rule's verdict: the phase is interruptible and, for an action, the new action interrupts this one."),
        ],
        query =>
        [
            ("area", ScriptArg.Of(query.Area)),
            ("body", ScriptArg.Of(query.Body)),
            ("actor", ScriptArg.Of(query.Actor)),
            ("action", ScriptArg.Of(query.Action)),
            ("phase", ScriptArg.Of(query.Phase)),
            ("phase_start_ms", ScriptArg.Of(query.PhaseStartMs)),
            ("now_ms", ScriptArg.Of(query.NowMs)),
            ("cause", ScriptArg.Of(query.Cause)),
            ("by", ScriptArg.Of(query.By ?? "")),
            ("by_data", ScriptArg.Of(query.ByData)),
        ],
        ExprType.Boolean,
        answer => new InterruptAnswer(answer!.Value.Boolean),
        readOnly: true);

    /// <summary>Which follow-up action an actor starts on its own when an action ends.</summary>
    public static HookPoint<FollowUpQuery, FollowUpAnswer> FollowUp { get; } = new(
        "tactics.follow_up",
        "Which action an actor starts on its own when one ends (a reload after a shot, sheathing a blade): one of the follow-ups that are ready, or null for none.",
        [
            new("area", ExprType.Text, "The area (module:id).", "area"),
            new("body", ExprType.Text, "The body the actor belongs to (for a party member, the party body)."),
            new("actor", ExprType.Text, "The actor: a party member's name, or the body's ID."),
            new("action", ExprType.Text, "The action that ended (module:id).", "timed_action"),
            new("now_ms", ExprType.Number, "The game time now, in milliseconds."),
            new("ready", ExprType.Text, "Its follow-ups whose conditions hold and that the actor may start now, in the order the action lists them.", "timed_action", List: true),
        ],
        query =>
        [
            ("area", ScriptArg.Of(query.Area)),
            ("body", ScriptArg.Of(query.Body)),
            ("actor", ScriptArg.Of(query.Actor)),
            ("action", ScriptArg.Of(query.Action)),
            ("now_ms", ScriptArg.Of(query.NowMs)),
            ("ready", ScriptArg.List(query.Ready)),
        ],
        ExprType.Text,
        answer => new FollowUpAnswer(answer?.Text),
        answerMayBeNull: true);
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
