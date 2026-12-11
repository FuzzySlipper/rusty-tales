using RustyTales.Core.Domains;

namespace RustyTales.Core.Campaigns;

/// <summary>Turn fights (<see cref="CombatDomain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private Wandering? _wandering;

    /// <summary>Wandering encounters rolled after a step.</summary>
    internal Wandering Wandering => _wandering ??= new(this);

    private Fights? _fights;

    /// <summary>The campaign's turn fights.</summary>
    public Fights Fights => _fights ??= new(this);
}
