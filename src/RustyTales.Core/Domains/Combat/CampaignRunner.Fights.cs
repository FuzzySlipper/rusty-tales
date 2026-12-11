using RustyTales.Core.Domains;

namespace RustyTales.Core.Campaigns;

/// <summary>Turn fights (<see cref="CombatDomain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private Fights? _fights;

    /// <summary>The campaign's turn fights.</summary>
    public Fights Fights => _fights ??= new(this);
}
