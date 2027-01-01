using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Grids;
using RustyTales.Kernel.Facts;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// The event suspended while a live combat owns campaign commands. Definitions
/// are resolved references in memory; SaveFile writes their qualified IDs and
/// the primitive continuation separately.
/// </summary>
public sealed class PendingCombatState
{
    public Definition? Event { get; init; }

    public required Definition Encounter { get; init; }

    public required Definition Combat { get; init; }

    public required CombatContinuationState Continuation { get; set; }

    /// <summary>Captured area position/facing when the fight uses <c>"layout": "from_area"</c>.</summary>
    public CombatAreaOrigin? AreaOrigin { get; init; }

    /// <summary>Optional setup, loot deferral, follow-up event, and tag options supplied for a dynamically launched fight.</summary>
    public DynamicCombatOptions? Options { get; init; }

    /// <summary>IDs of the characters made for this fight: its enemies, and whoever was summoned. They leave the campaign with it.</summary>
    public List<string> Created { get; } = [];

    /// <summary>Fighters who left the campaign during it, whose time was up: what it still tells of them.</summary>
    internal List<Character> Departed { get; } = [];

    /// <summary>Everyone in the fight, by character ID.</summary>
    public List<PendingCombatantSource> Participants { get; } = [];

    /// <summary>The presentation metadata captured before the first combat turn.</summary>
    public List<PendingFightMember> Members { get; } = [];

    /// <summary>Whether the terminal result has already been applied to campaign state.</summary>
    public bool Finalized { get; set; }

    /// <summary>The characters who fought, as the fight left them: what a finished fight shows while they go on.</summary>
    internal IReadOnlyList<Character> Ended { get; set; } = [];
}

/// <summary>One character in a saved fight: their ID, the side they came on and the name they go by in it.</summary>
public sealed record PendingCombatantSource(string Id, int Side, string Name)
{
    /// <summary>Its place in the party, or null when it is no member.</summary>
    public int? PartyIndex(CampaignState state) =>
        state.Party.FindIndex(member => member.Id == Id) is int index and >= 0 ? index : null;
}

/// <summary>Primitive form of a FightMember retained across a suspended event.</summary>
public sealed record PendingFightMember(
    string Name,
    int Side,
    string? DefinitionId,
    string? ClassId,
    decimal Start,
    decimal? Max,
    Cell? Position);

/// <summary>The typed result returned by a campaign-owned combat command.</summary>
public sealed record CampaignCombatCommandResult(
    bool Accepted,
    string? Reason,
    CombatObservation Observation,
    IReadOnlyList<PlayFact> Facts);

/// <summary>
/// Persisted setup and outcome options for fights launched dynamically via <c>start_combat</c> or
/// <c>wandering.select_encounter</c> (surprise, loot deferral, follow-up events, and caller tag).
/// </summary>
public sealed record DynamicCombatOptions(
    string? Surprise = null,
    int? SurpriseRounds = null,
    bool DeferLoot = false,
    string? OnWin = null,
    string? OnLose = null,
    string? OnFlee = null,
    string? OnDraw = null,
    string? Tag = null,
    string? OnSurrender = null,
    string? LootTable = null,
    Cell? PartyStart = null,
    Cell? EnemiesStart = null,
    bool FleeOnDraw = false,
    IReadOnlyList<string>? PartyMemberIds = null,
    bool? IncludeCompanions = null,
    bool NonLethal = false,
    bool Mirror = false,
    string? Layout = null)
{
    public bool IsEmpty =>
        Surprise is null
        && SurpriseRounds is null
        && !DeferLoot
        && OnWin is null
        && OnLose is null
        && OnFlee is null
        && OnDraw is null
        && Tag is null
        && OnSurrender is null
        && LootTable is null
        && PartyStart is null
        && EnemiesStart is null
        && !FleeOnDraw
        && (PartyMemberIds is null || PartyMemberIds.Count == 0)
        && IncludeCompanions is null
        && !NonLethal
        && !Mirror
        && Layout is null;
}
