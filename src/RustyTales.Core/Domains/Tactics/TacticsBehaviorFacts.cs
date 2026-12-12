using RustyTales.Kernel.Facts;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>A body with a behavior moves from state <c>From</c> to <c>To</c> at <c>AtMs</c>, after <c>Target</c> if it has one.</summary>
public sealed record BehaviorStateFact(string Area, string Body, string Name, string Behavior, string From, string To, string? Target, string? TargetName, long AtMs) : PlayFact
{
    public override string Kind => "behavior_state";

    public override (string Key, object Value)? Details => ("behavior_state", new { area = Area, body = Body, behavior = Behavior, from = From, to = To, target = Target, at_ms = AtMs });

    public override string Describe() => $"{Name} goes from {From} to {To} at {AtMs} ms{(TargetName is null ? "" : $", after {TargetName}")}.";
}

/// <summary>What each body with a behavior is doing and remembers (the <c>behaviors</c> command).</summary>
public sealed record BehaviorsFact(string Area, long AtMs, IReadOnlyList<BehaviorsFact.Entry> Bodies) : PlayFact
{
    public override string Kind => "behaviors";

    public override (string Key, object Value)? Details => ("behaviors", new
    {
        area = Area,
        at_ms = AtMs,
        bodies = Bodies.Select(entry => new
        {
            body = entry.Body,
            behavior = entry.Behavior,
            state = entry.State,
            since_ms = entry.SinceMs,
            target = entry.Target,
            seen = entry.SeenX is int x ? new[] { x, entry.SeenY!.Value } : null,
            seen_ms = entry.SeenMs,
            searched = entry.Searched,
            heard_ms = entry.HeardMs,
        }),
    });

    public override string Describe()
    {
        if (Bodies.Count == 0)
        {
            return "No body here has a behavior.";
        }

        List<string> lines = [$"Behaviors at {AtMs} ms:"];
        foreach (Entry entry in Bodies)
        {
            string after = entry.TargetName is null ? "" : $", after {entry.TargetName}";
            string seen = entry.SeenX is int x ? $", last saw a foe at [{x}, {entry.SeenY}] at {entry.SeenMs} ms{(entry.Searched ? " (searched there)" : "")}" : "";
            string heard = entry.HeardMs is long heardMs ? $", last heard a noise at {heardMs} ms" : "";
            lines.Add($"  {entry.Name} ({entry.Body}): {entry.State} since {entry.SinceMs} ms{after}{seen}{heard}");
        }

        return string.Join("\n", lines);
    }

    public sealed record Entry(string Body, string Name, string Behavior, string State, long SinceMs, string? Target, string? TargetName, int? SeenX, int? SeenY, long? SeenMs, bool Searched, long? HeardMs = null);
}
