using RustyTales.Core.Domains;

namespace RustyTales.Core.Campaigns;

/// <summary>Resting (<see cref="RestDomain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private Resting? _resting;

    /// <summary>Rest events: timed recovery, wandering encounters and camp ambushes.</summary>
    internal Resting Resting => _resting ??= new(this);
}
