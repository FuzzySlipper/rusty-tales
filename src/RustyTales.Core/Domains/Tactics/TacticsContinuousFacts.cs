using System.Globalization;
using RustyTales.Kernel.Facts;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>Emitted when attacking a body provokes a nearby faction ally into combat.</summary>
public sealed record BodyProvokedFact(string AreaId, string BodyId, string Name, string Faction, string TargetBodyId, long AtMs) : PlayFact
{
    public override string Kind => "body_provoked";

    public override string Describe() => $"{Name} ({Faction}) is provoked against {TargetBodyId}!";
}

/// <summary>Emitted when a defeated character body leaves a searchable corpse in the world.</summary>
public sealed record CorpseDroppedFact(string AreaId, string CorpseId, string Name, double X, double Y, double Z, long ExpiresAtMs) : PlayFact
{
    public override string Kind => "corpse_dropped";

    public override string Describe() =>
        string.Create(CultureInfo.InvariantCulture, $"{Name}'s corpse falls at [{X:F1}, {Y:F1}, {Z:F1}] (id: {CorpseId}).");
}

/// <summary>Emitted when the party loots a searchable corpse.</summary>
public sealed record CorpseLootedFact(string AreaId, string CorpseId, string Name, int ItemCount, decimal TotalCurrency) : PlayFact
{
    public override string Kind => "corpse_looted";

    public override string Describe() =>
        $"Searched {Name}'s corpse ({CorpseId}).";
}

/// <summary>Emitted when an unlooted corpse expires on the game clock.</summary>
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

/// <summary>Emitted when live combat pacing switches between real-time and turn-based, or advances round/phase.</summary>
public sealed record TacticsPacingFact(string AreaId, bool TurnBased, int Round, string Phase, string? CurrentActor, long MovementLeftMs) : PlayFact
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

        return "Combat pacing: turn-based (idle — no active foes).";
    }
}
