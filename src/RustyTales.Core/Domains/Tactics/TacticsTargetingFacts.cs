using RustyTales.Kernel.Facts;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// A 3D LOS-occluded blast detonated at (<c>X</c>, <c>Y</c>, <c>Z</c>) with radius <c>Radius</c>. With <c>Kilograms</c>
/// its front is still on its way to whoever it hits.
/// </summary>
public sealed record BlastFact(string Area, double X, double Y, double Z, double Radius, IReadOnlyList<string> HitBodies, long AtMs, double? Kilograms = null) : PlayFact
{
    public override string Kind => "blast";

    public override (string Key, object Value)? Details => ("blast", new
    {
        area = Area,
        origin = new[] { X, Y, Z },
        radius = Radius,
        hit_bodies = HitBodies,
        kilograms = Kilograms,
        at_ms = AtMs,
    });

    public override string Describe() => Kilograms is double kilograms
        ? $"A charge of {kilograms:0.###} kg goes off at [{X:F1}, {Y:F1}, {Z:F1}]."
        : HitBodies.Count > 0
        ? $"Blast at [{X:F1}, {Y:F1}, {Z:F1}] (r={Radius:F1}) strikes {string.Join(", ", HitBodies)}."
        : $"Blast at [{X:F1}, {Y:F1}, {Z:F1}] (r={Radius:F1}) hits nothing.";
}

/// <summary>An actor's action aims at <c>Target</c> at <c>AtMs</c>.</summary>
public sealed record ActionAimedFact(string Area, string Body, string Actor, string Name, string Action, string ActionName, string Target, string TargetName, long AtMs) : PlayFact
{
    public override string Kind => "action_aimed";

    public override (string Key, object Value)? Details => ("aimed", new { area = Area, body = Body, actor = Actor, name = Name, action = Action, target = Target, at_ms = AtMs });

    public override string Describe() => $"{Name}'s {ActionName} aims at {TargetName}.";
}

/// <summary>An actor's action struck nothing at its effect.</summary>
/// <param name="Reason"><c>no target</c> (no body in reach), <c>wall</c> (hit wall/geometry), or <c>range</c> (reached max range without hitting anything).</param>
public sealed record ActionMissedFact(
    string Area,
    string Body,
    string Actor,
    string Name,
    string Action,
    string ActionName,
    string Reason,
    long AtMs,
    double? ImpactX = null,
    double? ImpactY = null,
    double? ImpactZ = null) : PlayFact
{
    public override string Kind => "action_missed";

    public override (string Key, object Value)? Details => ("missed", new
    {
        area = Area,
        body = Body,
        actor = Actor,
        name = Name,
        action = Action,
        reason = Reason,
        at_ms = AtMs,
        impact = ImpactX is double ix && ImpactY is double iy && ImpactZ is double iz ? new[] { ix, iy, iz } : null,
    });

    public override string Describe() => Reason switch
    {
        "wall" => $"{Name}'s {ActionName} strikes the wall.",
        "range" => $"{Name}'s {ActionName} reaches max range without hitting anything.",
        _ => $"{Name}'s {ActionName} has nothing in reach.",
    };
}

/// <summary>
/// A shot or blow from <c>Source</c> (a timed action or a projectile event) struck
/// <c>Struck</c>, standing at (<c>X</c>, <c>Y</c>), at <c>AtMs</c>. For the party
/// body, <c>Member</c> is the displayed member name and <c>MemberId</c> is its ID.
/// <c>ByBody</c> and <c>ByActor</c> are
/// null for a shot no one loosed (a trap); <c>Projectile</c> is null for a hitscan
/// shot or a blow.
/// </summary>
public sealed record BodyHitFact(string Area, string Struck, string Name, string? Member, string? ByBody, string? ByActor, string? ByName, string Source, long? Projectile, int X, int Y, long AtMs, string? MemberId = null) : PlayFact
{
    public override string Kind => "body_hit";

    public override (string Key, object Value)? Details => ("hit", new
    {
        area = Area,
        body = Struck,
        name = Name,
        member = Member,
        member_id = MemberId,
        by_body = ByBody,
        by_actor = ByActor,
        source = Source,
        projectile = Projectile,
        at = new[] { X, Y },
        at_ms = AtMs,
    });

    public override string Describe()
    {
        string by = Projectile is long shot
            ? $"Shot {shot}{(ByName is null ? "" : $" ({ByName})")}"
            : ByName ?? "A blow";
        return $"{by} strikes {Member ?? Name}{(Member is null ? "" : $" of {Name}")} at [{X}, {Y}] at {AtMs} ms.";
    }
}

/// <summary>
/// A shot leaves (<c>FromX</c>, <c>FromY</c>) at <c>StartMs</c> and would reach
/// (<c>ToX</c>, <c>ToY</c>), the last cell of its flight, <c>DurationMs</c> later,
/// crossing one cell every <c>CellMs</c>. A <see cref="BodyHitFact"/> or a
/// <see cref="ProjectileStoppedFact"/> ends it.
/// </summary>
public sealed record ProjectileMotionFact(string Area, long Projectile, string? ByBody, string? ByActor, string Source, int FromX, int FromY, int ToX, int ToY, int CellMs, long StartMs, long DurationMs) : PlayFact
{
    public override string Kind => "projectile_motion";

    public override (string Key, object Value)? Details => ("projectile", new
    {
        area = Area,
        projectile = Projectile,
        by_body = ByBody,
        by_actor = ByActor,
        source = Source,
        from = new[] { FromX, FromY },
        to = new[] { ToX, ToY },
        cell_ms = CellMs,
        start_ms = StartMs,
        duration_ms = DurationMs,
    });

    public override string Describe() => $"Shot {Projectile} flies from [{FromX}, {FromY}] toward [{ToX}, {ToY}] ({StartMs}-{StartMs + DurationMs} ms).";
}

/// <summary>A shot stopped at (<c>X</c>, <c>Y</c>) at <c>AtMs</c> without striking a body.</summary>
/// <param name="Reason"><c>wall</c> or <c>range</c>.</param>
/// <param name="Source">Optional qualified ID of the timed_action or event that fired this projectile, used to trigger world-hit <c>fx_cue.hit</c> visuals/audio.</param>
/// <param name="HitX">Optional exact continuous 3D impact X coordinate (east).</param>
/// <param name="HitY">Optional exact continuous 3D impact Y coordinate (south).</param>
/// <param name="HitZ">Optional exact continuous 3D impact Z elevation (up).</param>
public sealed record ProjectileStoppedFact(
    string Area,
    long Projectile,
    int X,
    int Y,
    string Reason,
    long AtMs,
    string? Source = null,
    double? HitX = null,
    double? HitY = null,
    double? HitZ = null) : PlayFact
{
    public override string Kind => "projectile_stopped";

    public override (string Key, object Value)? Details => ("stopped", new { area = Area, projectile = Projectile, at = new[] { X, Y }, reason = Reason, at_ms = AtMs });

    public override string Describe() => Reason == "wall"
        ? $"Shot {Projectile} strikes the wall at [{X}, {Y}] at {AtMs} ms."
        : $"Shot {Projectile} falls spent at [{X}, {Y}] at {AtMs} ms.";
}

/// <summary>The bodies an actor's action reaches now (the <c>targets</c> command).</summary>
public sealed record TargetsFact(string Area, string Body, string Actor, string Name, string Action, string ActionName, string? Why, IReadOnlyList<TargetsFact.Candidate> Candidates, string? Chosen) : PlayFact
{
    /// <param name="Seen">Whether the actor sees it; <c>BlockedBy</c> is what is in the way otherwise (a body ID, or <c>wall</c>).</param>
    public sealed record Candidate(string Body, string Name, int X, int Y, int Ahead, int Side, int Distance, bool Seen, string? BlockedBy);

    public override string Kind => "targets";

    public override (string Key, object Value)? Details => ("targets", new
    {
        area = Area,
        body = Body,
        actor = Actor,
        action = Action,
        why = Why,
        chosen = Chosen,
        candidates = Candidates.Select(candidate => new
        {
            body = candidate.Body,
            at = new[] { candidate.X, candidate.Y },
            ahead = candidate.Ahead,
            side = candidate.Side,
            distance = candidate.Distance,
            seen = candidate.Seen,
            blocked_by = candidate.BlockedBy,
        }).ToList(),
    });

    public override string Describe()
    {
        if (Why is not null)
        {
            return $"{Name} can't aim {ActionName}: {Why}.";
        }

        IEnumerable<string> lines = Candidates.Select(candidate =>
            $"  {candidate.Name} ({candidate.Body}) at [{candidate.X}, {candidate.Y}]: {candidate.Ahead} ahead, {Side(candidate.Side)}{(candidate.Seen ? "" : $", unseen past {candidate.BlockedBy}")}{(candidate.Body == Chosen ? " <- aims here" : "")}");
        return string.Join("\n", lines.Prepend(Candidates.Count == 0 ? $"{Name}'s {ActionName} reaches nothing." : $"{Name}'s {ActionName} reaches:"));
    }

    private static string Side(int side) => side switch
    {
        0 => "straight on",
        < 0 => $"{-side} left",
        _ => $"{side} right",
    };
}

/// <summary>Whether <c>From</c> sees <c>To</c>; <c>BlockedBy</c> is what is in the way otherwise (a body ID, <c>wall</c> or <c>smoke</c>).</summary>
public sealed record SightFact(string Area, string From, string FromName, string To, string ToName, bool Seen, string? BlockedBy, string? BlockedByName) : PlayFact
{
    public override string Kind => "sight";

    public override (string Key, object Value)? Details => ("sight", new { area = Area, from = From, to = To, seen = Seen, blocked_by = BlockedBy });

    public override string Describe() => Seen
        ? $"{FromName} can see {ToName}."
        : $"{FromName} can't see {ToName}: {BlockedByName ?? (BlockedBy == "smoke" ? "smoke" : "a wall")} is in the way.";
}
