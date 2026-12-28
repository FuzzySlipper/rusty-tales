using RustyTales.Kernel.Facts;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>Where a body stands: its cell, facing and the slots it takes there.</summary>
public sealed record BodyPose(int X, int Y, string Facing, IReadOnlyList<string> Slots)
{
    public object Json => new { x = X, y = Y, facing = Facing, slots = Slots };

    public string Cell => $"[{X}, {Y}]";
}

/// <summary>
/// A body starts a motion: a step, dodge or turn, which commits at
/// <c>StartMs + DurationMs</c> (a <see cref="BodyArrivedFact"/>) unless it is
/// cancelled first (a <see cref="BodyCancelledFact"/>); or a knockback, which has
/// already moved it and takes <c>DurationMs</c> to show; or <c>displaced</c>: moved
/// aside at once (in 0 ms) from a cell the party took. Times are game-clock
/// milliseconds.
/// </summary>
public sealed record BodyMotionFact(string Area, string Body, string Name, string Motion, BodyPose From, BodyPose To, long StartMs, int DurationMs, bool VisibleToParty = true) : PlayFact
{
    public override string Kind => "body_motion";

    public override (string Key, object Value)? Details => ("motion", new
    {
        area = Area,
        body = Body,
        name = Name,
        motion = Motion,
        from = From.Json,
        to = To.Json,
        start_ms = StartMs,
        duration_ms = DurationMs,
    });

    public override string Describe() => Motion switch
    {
        "turn" => $"{Name} turns to face {To.Facing} ({StartMs}-{StartMs + DurationMs} ms).",
        "knockback" => $"{Name} is knocked back to {To.Cell} ({StartMs}-{StartMs + DurationMs} ms).",
        "displaced" => $"{Name} is pushed aside to {To.Cell} at {StartMs} ms.",
        _ => $"{Name} {(Motion == "dodge" ? "dodges" : "steps")} from {From.Cell} to {To.Cell} ({StartMs}-{StartMs + DurationMs} ms).",
    };
}

/// <summary>A body's step, dodge or turn committed: it now stands at <c>At</c>.</summary>
public sealed record BodyArrivedFact(string Area, string Body, string Name, string Motion, BodyPose At, long AtMs, bool VisibleToParty = true) : PlayFact
{
    public override string Kind => "body_arrived";

    public override (string Key, object Value)? Details => ("arrived", new { area = Area, body = Body, name = Name, motion = Motion, at = At.Json, at_ms = AtMs });

    public override string Describe() => Motion == "turn"
        ? $"{Name} faces {At.Facing} at {AtMs} ms."
        : $"{Name} reaches {At.Cell} at {AtMs} ms.";
}

/// <summary>A body's motion stopped before it committed; the body stays at <c>At</c>, where it started.</summary>
/// <param name="Reason"><c>blocked</c> (the way closed), <c>knockback</c>, <c>moved</c> (something else moved it) or <c>displaced</c> (the party took the cell it stood in or was stepping into).</param>
public sealed record BodyCancelledFact(string Area, string Body, string Name, string Motion, BodyPose At, BodyPose Intended, string Reason, long AtMs, bool VisibleToParty = true) : PlayFact
{
    public override string Kind => "body_cancelled";

    public override (string Key, object Value)? Details => ("cancelled", new
    {
        area = Area,
        body = Body,
        name = Name,
        motion = Motion,
        at = At.Json,
        intended = Intended.Json,
        reason = Reason,
        at_ms = AtMs,
    });

    public override string Describe() => $"{Name}'s {Motion} to {Intended.Cell} is cut short at {AtMs} ms ({Reason}); it stays at {At.Cell}.";
}

/// <summary>A body that moves on its own couldn't start toward a cell and waits for it.</summary>
public sealed record BodyBlockedFact(string Area, string Body, string Name, int X, int Y, string Reason, long AtMs, bool VisibleToParty = true) : PlayFact
{
    public override string Kind => "body_blocked";

    public override (string Key, object Value)? Details => ("blocked", new { area = Area, body = Body, name = Name, x = X, y = Y, reason = Reason, at_ms = AtMs });

    public override string Describe() => $"{Name} waits for [{X}, {Y}] at {AtMs} ms: {Reason}.";
}

/// <summary>The bodies in an area: where each stands and whether it is ready or in a motion.</summary>
public sealed record BodiesFact(string Area, long NowMs, IReadOnlyList<BodiesFact.Entry> Bodies) : PlayFact
{
    public sealed record Entry(string Id, string Name, BodyPose At, string? Motion, BodyPose? To, long? EndMs);

    public override string Kind => "bodies";

    public override (string Key, object Value)? Details => ("bodies", new
    {
        area = Area,
        now_ms = NowMs,
        bodies = Bodies.Select(body => new
        {
            id = body.Id,
            name = body.Name,
            at = body.At.Json,
            ready = body.Motion is null,
            motion = body.Motion,
            to = body.To?.Json,
            end_ms = body.EndMs,
        }).ToList(),
    });

    public override string Describe() => string.Join("\n", Bodies.Select(body =>
    {
        string slots = string.Join(",", body.At.Slots);
        string state = body.Motion is null ? "ready" : $"{body.Motion} to {body.To!.Cell} facing {body.To.Facing} until {body.EndMs} ms";
        return $"  {body.Id} ({body.Name}) at {body.At.Cell} facing {body.At.Facing} in {slots}: {state}";
    }).Prepend($"Bodies at {NowMs} ms:"));
}

/// <summary>
/// An actor's action enters a phase (windup, commit, effect or recovery) at
/// <c>StartMs</c> for <c>DurationMs</c> game milliseconds. The next phase (or
/// <see cref="ActionDoneFact"/>) follows at <c>StartMs + DurationMs</c> unless an
/// <see cref="ActionInterruptedFact"/> cuts it short first.
/// </summary>
/// <param name="Actor">A party character's permanent ID, or the body's ID for a body acting as itself.</param>
/// <param name="FollowUp">The actor started the action on its own after another one.</param>
/// <param name="ActionStartMs">When the action's first phase began.</param>
/// <param name="ActionMs">How long all the action's phases last together.</param>
public sealed record ActionPhaseFact(string Area, string Body, string Actor, string Name, string Action, string ActionName, string Phase, long StartMs, long DurationMs, bool FollowUp, long ActionStartMs, long ActionMs) : PlayFact
{
    public override string Kind => "action_phase";

    public override (string Key, object Value)? Details => ("phase", new
    {
        area = Area,
        body = Body,
        actor = Actor,
        name = Name,
        action = Action,
        phase = Phase,
        start_ms = StartMs,
        duration_ms = DurationMs,
        follow_up = FollowUp,
    });

    public override string Describe() => Phase == "windup" && FollowUp
        ? $"{Name} goes on to {ActionName}: windup ({StartMs}-{StartMs + DurationMs} ms)."
        : $"{Name}'s {ActionName}: {Phase} ({StartMs}-{StartMs + DurationMs} ms).";
}

/// <summary>An actor released a held windup action at <c>AtMs</c>, finalizing its charge fraction (0 to 1).</summary>
public sealed record ActionReleasedFact(string Area, string Body, string Actor, string Name, string Action, string ActionName, long HeldMs, decimal Charge, long AtMs) : PlayFact
{
    public override string Kind => "action_released";

    public override (string Key, object Value)? Details => ("released", new
    {
        area = Area,
        body = Body,
        actor = Actor,
        name = Name,
        action = Action,
        held_ms = HeldMs,
        charge = Charge,
        at_ms = AtMs,
    });

    public override string Describe() => $"{Name} releases {ActionName} at {AtMs} ms (held {HeldMs} ms, charge {Math.Round(Charge * 100m, 0)}%).";
}

/// <summary>An actor's action finished its recovery at <c>AtMs</c>.</summary>
public sealed record ActionDoneFact(string Area, string Body, string Actor, string Name, string Action, string ActionName, long AtMs) : PlayFact
{
    public override string Kind => "action_done";

    public override (string Key, object Value)? Details => ("done", new { area = Area, body = Body, actor = Actor, name = Name, action = Action, at_ms = AtMs });

    public override string Describe() => $"{Name} finishes {ActionName} at {AtMs} ms.";
}

/// <summary>An actor's action was cut short in <c>Phase</c> at <c>AtMs</c>; it has no further effect.</summary>
/// <param name="Cause"><c>action</c> (the actor started <c>By</c>), <c>knockback</c>, <c>event</c> (<c>By</c> is the event), <c>order</c> or <c>item</c> (the item it used is gone).</param>
public sealed record ActionInterruptedFact(string Area, string Body, string Actor, string Name, string Action, string ActionName, string Phase, string Cause, string? By, long AtMs) : PlayFact
{
    public override string Kind => "action_interrupted";

    public override (string Key, object Value)? Details => ("interrupted", new
    {
        area = Area,
        body = Body,
        actor = Actor,
        name = Name,
        action = Action,
        phase = Phase,
        cause = Cause,
        by = By,
        at_ms = AtMs,
    });

    public override string Describe() => $"{Name}'s {ActionName} is cut short in its {Phase} at {AtMs} ms ({Cause}{(By is null ? "" : $": {By}")}).";
}

/// <summary>What each actor of an area is doing and which of its actions it may start (the ready command).</summary>
public sealed record ReadinessFact(string Area, long NowMs, IReadOnlyList<ReadinessFact.Actor> Actors) : PlayFact
{
    /// <param name="Why">Why the actor can't start it now, or null when it can.</param>
    public sealed record Option(string Action, string Name, string? Why, long? CooldownUntilMs);

    public sealed record Actor(string Body, string Id, string Name, string? Action, string? ActionName, string? Phase, long? PhaseEndMs, long? EndMs, long? ReadyMs, IReadOnlyList<Option> Options);

    public override string Kind => "readiness";

    public override (string Key, object Value)? Details => ("readiness", new
    {
        area = Area,
        now_ms = NowMs,
        actors = Actors.Select(actor => new
        {
            body = actor.Body,
            actor = actor.Id,
            name = actor.Name,
            action = actor.Action,
            phase = actor.Phase,
            phase_end_ms = actor.PhaseEndMs,
            end_ms = actor.EndMs,
            ready_ms = actor.ReadyMs,
            actions = actor.Options.Select(option => new { action = option.Action, ready = option.Why is null, why = option.Why, cooldown_until_ms = option.CooldownUntilMs }).ToList(),
        }).ToList(),
    });

    public override string Describe() => string.Join("\n", Actors.SelectMany(actor =>
    {
        string doing = actor.Action is null
            ? "idle"
            : $"{actor.ActionName} {actor.Phase} until {actor.PhaseEndMs} ms, done at {actor.EndMs} ms";
        IEnumerable<string> options = actor.Options.Select(option => $"    {option.Name}: {option.Why ?? "ready"}");
        return options.Prepend($"  {actor.Name} ({actor.Body}): {doing}{(actor.ReadyMs is long ready ? $"; acts again from {ready} ms" : "")}");
    }).Prepend($"Readiness at {NowMs} ms:"));
}

/// <summary>
/// <c>act &lt;action&gt; all</c> passed over an actor that lists the action but couldn't start
/// it: <c>Reason</c> says why, as <c>act</c> would have refused it.
/// </summary>
public sealed record ActSkippedFact(string Area, string Body, string Actor, string Name, string Action, string Reason, long AtMs) : PlayFact
{
    public override string Kind => "act_skipped";

    public override (string Key, object Value)? Details => ("skipped", new { area = Area, body = Body, actor = Actor, name = Name, action = Action, reason = Reason, at_ms = AtMs });

    public override string Describe() => $"Skipped: {Reason}";
}
