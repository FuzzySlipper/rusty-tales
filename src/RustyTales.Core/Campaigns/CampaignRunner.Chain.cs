namespace RustyTales.Core.Campaigns;

/// <summary>The event chain (<see cref="EventChain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private EventChain? _chain;

    /// <summary>Runs event chains.</summary>
    internal EventChain Chain => _chain ??= new(this);
}
