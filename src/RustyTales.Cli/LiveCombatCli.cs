using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Kernel.Facts;

namespace RustyTales.Cli;

/// <summary>One campaign transcript step, optionally carrying a live combat result.</summary>
internal sealed record PlayStep(
    string? Command,
    IReadOnlyList<PlayFact> Facts,
    CampaignCombatCommandResult? Combat = null,
    string? Error = null,
    bool Trace = false,
    CombatBehaviorTrace? BehaviorTrace = null);
