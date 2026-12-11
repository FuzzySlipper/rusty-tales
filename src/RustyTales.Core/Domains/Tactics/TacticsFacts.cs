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
/// already moved it and takes <c>DurationMs</c> to show. Times are game-clock
/// milliseconds.
/// </summary>
public sealed record BodyMotionFact(string Area, string Body, string Name, string Motion, BodyPose From, BodyPose To, long StartMs, int DurationMs) : PlayFact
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
        _ => $"{Name} {(Motion == "dodge" ? "dodges" : "steps")} from {From.Cell} to {To.Cell} ({StartMs}-{StartMs + DurationMs} ms).",
    };
}

/// <summary>A body's step, dodge or turn committed: it now stands at <c>At</c>.</summary>
public sealed record BodyArrivedFact(string Area, string Body, string Name, string Motion, BodyPose At, long AtMs) : PlayFact
{
    public override string Kind => "body_arrived";

    public override (string Key, object Value)? Details => ("arrived", new { area = Area, body = Body, name = Name, motion = Motion, at = At.Json, at_ms = AtMs });

    public override string Describe() => Motion == "turn"
        ? $"{Name} faces {At.Facing} at {AtMs} ms."
        : $"{Name} reaches {At.Cell} at {AtMs} ms.";
}

/// <summary>A body's motion stopped before it committed; the body stays at <c>At</c>, where it started.</summary>
/// <param name="Reason"><c>blocked</c> (the way closed), <c>knockback</c> or <c>moved</c> (something else moved it).</param>
public sealed record BodyCancelledFact(string Area, string Body, string Name, string Motion, BodyPose At, BodyPose Intended, string Reason, long AtMs) : PlayFact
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
public sealed record BodyBlockedFact(string Area, string Body, string Name, int X, int Y, string Reason, long AtMs) : PlayFact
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
