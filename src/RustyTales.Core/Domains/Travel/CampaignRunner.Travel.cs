using RustyTales.Core.Domains;

namespace RustyTales.Core.Campaigns;

/// <summary>Journeys that take time, over this runner.</summary>
public sealed partial class CampaignRunner
{
    private Journeys? _journeys;

    /// <summary>Every journey that takes time and may cost a fare.</summary>
    internal Journeys Journeys => _journeys ??= new(this);
}
