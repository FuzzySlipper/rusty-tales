using System.Globalization;
using RustyTales.Kernel.Facts;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>Emitted when attacking a body provokes a nearby faction ally into combat.</summary>
public sealed record BodyProvokedFact(string AreaId, string BodyId, string Name, string Faction, string TargetBodyId, long AtMs) : PlayFact
{
    public override string Kind => "body_provoked";

    public override string Describe() => $"{Name} ({Faction}) is provoked against {TargetBodyId}!";
}

/// <summary>Emitted when a defeated body gets up where it lay, one of its members no longer being down.</summary>
public sealed record BodyRoseFact(string AreaId, string BodyId, string Name, int X, int Y, long AtMs) : PlayFact
{
    public override string Kind => "body_rose";

    public override string Describe() => $"{Name} gets up at [{X}, {Y}].";
}

/// <summary>Emitted for each member of a defeated body left lying in the world to be searched. <c>CorpseId</c> is the character's ID.</summary>
public sealed record CorpseDroppedFact(string AreaId, string CorpseId, string Name, double X, double Y, double Z, long ExpiresAtMs) : PlayFact
{
    public override string Kind => "corpse_dropped";

    public override string Describe() =>
        string.Create(CultureInfo.InvariantCulture, $"{Name}'s corpse falls at [{X:F1}, {Y:F1}, {Z:F1}] (id: {CorpseId}).");
}

/// <summary>Emitted when the party takes what a fallen character (<c>CorpseId</c>) carried.</summary>
public sealed record CorpseLootedFact(string AreaId, string CorpseId, string Name, int ItemCount, decimal TotalCurrency) : PlayFact
{
    public override string Kind => "corpse_looted";

    public override string Describe() =>
        $"Searched {Name}'s corpse ({CorpseId}).";
}

/// <summary>Emitted when a fallen character (<c>CorpseId</c>) can no longer be searched.</summary>
public sealed record CorpseExpiredFact(string AreaId, string CorpseId, string Name, long AtMs) : PlayFact
{
    public override string Kind => "corpse_expired";

    public override string Describe() => $"{Name}'s remains fade away.";
}

/// <summary>Emitted when a tactical area respawns its defeated bodies and seeded spawners after multi-day absence.</summary>
public sealed record AreaRespawnedFact(string AreaId, int Generation, int SpawnedCount, decimal Day) : PlayFact
{
    public override string Kind => "area_respawned";

    public override string Describe() =>
        string.Create(CultureInfo.InvariantCulture, $"Area {AreaId} respawned (generation {Generation}, {SpawnedCount} encounters, day {Day:0.##}).");
}

/// <summary>An order of a round of simultaneous turns was given, or was lost because it had become impossible (then <paramref name="Reason"/> says why, and what the fighter does instead).</summary>
public sealed record RoundOrderFact(string AreaId, string ActorId, string Name, string Order, string State, string? Reason, long AtMs) : PlayFact
{
    public override string Kind => "round_order";

    public override string Describe() => State == "given"
        ? $"{Name} will {Order}."
        : $"{Name}'s order to {Order} is lost: {Reason!.TrimEnd('.')}.";
}

/// <summary>Emitted when live combat pacing switches between real-time and turn-based, or advances round/phase.</summary>
public sealed record TacticsPacingFact(string AreaId, bool TurnBased, int Round, string Phase, string? CurrentActor, long MovementLeftMs, bool Simultaneous = false) : PlayFact
{
    public override string Kind => "tactics_pacing";

    public override string Describe()
    {
        if (!TurnBased)
        {
            return "Combat pacing: real-time.";
        }

        if (Phase == "movement")
        {
            return $"Turn-based Round {Round} — movement phase ({MovementLeftMs}ms left; turning is free).";
        }

        if (Phase == "action" && CurrentActor is not null)
        {
            return $"Turn-based Round {Round} — {CurrentActor}'s turn.";
        }

        if (Phase == "orders")
        {
            return $"Simultaneous Round {Round} — orders wanted from {CurrentActor}.";
        }

        if (Phase == "landing")
        {
            return $"Simultaneous Round {Round} — everyone acts at once.";
        }

        return "Combat pacing: turn-based (idle — no active foes).";
    }
}
