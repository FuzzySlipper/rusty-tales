using RustyTales.Core.Domains;

namespace RustyTales.Core.Campaigns;

/// <summary>Crafting (<see cref="CraftingDomain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private Crafting? _crafting;

    /// <summary>The recipes the party can make, and crafting one.</summary>
    public Crafting Crafting => _crafting ??= new(this);
}
