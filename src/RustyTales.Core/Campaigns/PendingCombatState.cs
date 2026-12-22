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

    /// <summary>How each continuation ID is reconstructed without encounter rerolls.</summary>
    public List<PendingCombatantSource> Participants { get; } = [];

    /// <summary>The presentation metadata captured before the first combat turn.</summary>
    public List<PendingFightMember> Members { get; } = [];

    /// <summary>Whether the terminal result has already been applied to campaign state.</summary>
    public bool Finalized { get; set; }

    /// <summary>The characters who fought, as the fight left them: what a finished fight shows while they go on.</summary>
    internal IReadOnlyList<Character> Ended { get; set; } = [];
}

/// <summary>The source identity for one saved combatant.</summary>
public sealed record PendingCombatantSource(
    string Id,
    int Side,
    string Name,
    string? MonsterId,
    string? CharacterId)
{
    /// <summary>Its place in the party, or null when it is no member.</summary>
    public int? PartyIndex(CampaignState state) =>
        CharacterId is string id && state.Party.FindIndex(member => member.Id == id) is int index and >= 0 ? index : null;
}

/// <summary>Primitive form of a FightMember retained across a suspended event.</summary>
public sealed record PendingFightMember(
    string Name,
    int Side,
    string? MonsterId,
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
