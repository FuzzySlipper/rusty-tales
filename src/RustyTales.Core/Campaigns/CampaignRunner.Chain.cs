using RustyTales.Core.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

/// <summary>The event chain (<see cref="EventChain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private EventChain? _chain;

    /// <summary>Runs event chains.</summary>
    internal EventChain Chain => _chain ??= new(this);

    // The kernel-track files (Actors.cs, OnMapCombat.cs; 11560) run chains through this.
    private void RunChain(Definition start, DiceRoller dice, List<PlayFact> facts) => Chain.Run(start, dice, facts);
}
