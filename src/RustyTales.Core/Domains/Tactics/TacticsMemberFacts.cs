using RustyTales.Kernel.Facts;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>A member of a body falls at <c>AtMs</c>: the combat's defeated rule holds for it after a hit.</summary>
public sealed record MemberDownFact(string Area, string Body, string BodyName, string Member, string Name, long AtMs) : PlayFact
{
    public override string Kind => "member_down";

    public override (string Key, object Value)? Details => ("member_down", new { area = Area, body = Body, member = Member, at_ms = AtMs });

    public override string Describe() => Name == BodyName ? $"{Name} is down at {AtMs} ms." : $"{Name} of {BodyName} is down at {AtMs} ms.";
}

/// <summary>A member's condition ends at <c>AtMs</c>: the game clock reached its clock-millisecond timer.</summary>
public sealed record MemberConditionEndedFact(string Area, string Body, string BodyName, string Member, string Name, string Condition, long AtMs) : PlayFact
{
    public override string Kind => "member_condition_ended";

    public override (string Key, object Value)? Details => ("member_condition_ended", new { area = Area, body = Body, member = Member, condition = Condition, at_ms = AtMs });

    public override string Describe() => Name == BodyName ? $"{Name} is no longer {Condition} at {AtMs} ms." : $"{Name} of {BodyName} is no longer {Condition} at {AtMs} ms.";
}

/// <summary>Every member of a body is down at <c>AtMs</c>: it leaves the area for good.</summary>
public sealed record BodyDefeatedFact(string Area, string Body, string Name, int X, int Y, long AtMs) : PlayFact
{
    public override string Kind => "body_defeated";

    public override (string Key, object Value)? Details => ("body_defeated", new { area = Area, body = Body, at = new[] { X, Y }, at_ms = AtMs });

    public override string Describe() => $"{Name} is defeated at [{X}, {Y}] at {AtMs} ms.";
}

/// <summary>Each body's members, their tracks and conditions and whether they are down, and the bodies defeated here (the <c>members</c> command).</summary>
public sealed record MembersFact(string Area, long AtMs, IReadOnlyList<MembersFact.Entry> Members, IReadOnlyList<string> Defeated) : PlayFact
{
    public override string Kind => "members";

    public override (string Key, object Value)? Details => ("members", new
    {
        area = Area,
        at_ms = AtMs,
        members = Members.Select(entry => new
        {
            body = entry.Body,
            member = entry.Member,
            name = entry.Name,
            tracks = entry.Tracks.ToDictionary(track => track.Id, track => new { current = track.Current, max = track.Max }),
            conditions = entry.Conditions,
            down = entry.Down,
            position = entry.Position,
        }),
        defeated = Defeated,
    });

    public override string Describe()
    {
        List<string> lines = [$"Members at {AtMs} ms:"];
        foreach (Entry entry in Members)
        {
            string tracks = string.Join(", ", entry.Tracks.Select(track => $"{track.Id} {track.Current?.ToString() ?? "-"}{(track.Max is decimal max ? $"/{max}" : "")}"));
            string conditions = entry.Conditions.Count == 0 ? "" : $"; {string.Join(", ", entry.Conditions)}";
            string at = entry.Position is null ? "" : $" at {entry.Position}";
            lines.Add($"  {entry.Name} ({entry.Member}) of {entry.BodyName}{at}: {tracks}{conditions}{(entry.Down ? "; down" : "")}");
        }

        if (Defeated.Count > 0)
        {
            lines.Add($"  defeated here: {string.Join(", ", Defeated)}");
        }

        return string.Join("\n", lines);
    }

    public sealed record Track(string Id, decimal? Current, decimal? Max);

    public sealed record Entry(string Body, string BodyName, string Member, string Name, IReadOnlyList<Track> Tracks, IReadOnlyList<string> Conditions, bool Down, string? Position = null);
}
