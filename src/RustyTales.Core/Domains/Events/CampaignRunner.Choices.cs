using RustyTales.Core.Domains;

namespace RustyTales.Core.Campaigns;

/// <summary>An event chain's choices (<see cref="ChoicesDomain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private Choices? _choices;
    private Payments? _payments;

    /// <summary>The waiting menu, check or payment and choose.</summary>
    public Choices Choices => _choices ??= new(this);

    /// <summary>Pay events.</summary>
    internal Payments Payments => _payments ??= new(this);
}
