using System.Globalization;
using RustyTales.Kernel.Facts;

namespace RustyTales.Core.Domains;

/// <summary>One candidate evaluated by the 3D reticle in a continuous area.</summary>
public sealed record WorldTargetSummary(
    string Id,
    string Name,
    string Kind,
    double X,
    double Y,
    double Z,
    double Distance,
    double Reach,
    double YawDelta,
    double PitchDelta,
    bool InCone,
    bool InReach,
    bool InSight,
    bool Acquirable,
    bool Focused,
    bool Locked,
    bool Trapped,
    bool Opened,
    string Label,
    string? Place = null);

/// <summary>Play fact emitted by <c>targets</c> in a continuous 3D area listing reticle candidates and focus.</summary>
public sealed record WorldTargetsFact(
    string? FocusedId,
    string? ContextId,
    string? ContextReason,
    IReadOnlyList<WorldTargetSummary> Candidates) : PlayFact
{
    public override string Kind => "world_targets";

    public override string Describe()
    {
        if (Candidates.Count == 0)
        {
            return "No 3D targets in range.";
        }

        List<string> lines = [];
        foreach (WorldTargetSummary c in Candidates)
        {
            string mark = c.Focused ? "*" : " ";
            List<string> tags = [];
            if (!c.InReach) tags.Add("out of reach");
            if (!c.InSight) tags.Add("blocked");
            if (!c.InCone) tags.Add("off aim");
            if (c.Locked) tags.Add("locked");
            if (c.Trapped) tags.Add("trapped");
            if (c.Opened) tags.Add("opened");
            string suffix = tags.Count > 0 ? $" [{string.Join(", ", tags)}]" : "";
            lines.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"{mark} {c.Id} ({c.Kind}): {c.Name} @ {c.Distance:F2}u{suffix}"));
        }

        return string.Join(Environment.NewLine, lines);
    }
}

/// <summary>Play fact emitted when the party interacts with a 3D world surface, fixture, door, container, or character.</summary>
public sealed record WorldInteractionFact(
    string AreaId,
    string TargetId,
    string TargetName,
    string TargetKind,
    string Verb,
    string Outcome) : PlayFact
{
    public override string Kind => "world_interaction";

    public override string Describe() => $"{Verb} {TargetName} ({TargetId}): {Outcome}.";
}

/// <summary>Play fact emitted when a perception-gated 3D secret is discovered.</summary>
public sealed record WorldSecretFoundFact(
    string AreaId,
    string TargetId,
    string TargetName,
    string Method,
    string? Discoverer) : PlayFact
{
    public override string Kind => "world_secret_found";

    public override string Describe() => string.IsNullOrWhiteSpace(Discoverer)
        ? $"Discovered secret '{TargetName}' ({TargetId}) via {Method}."
        : $"{Discoverer} discovered secret '{TargetName}' ({TargetId}) via {Method}.";
}

/// <summary>Play fact emitted when an armed trap on a 3D container or fixture triggers or is disarmed.</summary>
public sealed record WorldTrapFact(
    string AreaId,
    string TargetId,
    string TargetName,
    bool Disarmed) : PlayFact
{
    public override string Kind => "world_trap";

    public override string Describe() => Disarmed
        ? $"Disarmed the trap on {TargetName} ({TargetId})."
        : $"A trap triggers on {TargetName} ({TargetId})!";
}
