using RustyTales.Core.Domains;

namespace RustyTales.Core.Campaigns;

/// <summary>The town services (<see cref="ShopDomain"/>, <see cref="TempleDomain"/>, <see cref="TrainingDomain"/>, <see cref="TavernDomain"/>), each over this runner.</summary>
public sealed partial class CampaignRunner
{
    private Shop? _shop;
    private Temple? _temple;
    private Trainer? _trainer;
    private Tavern? _tavern;

    /// <summary>The shop the party may be inside.</summary>
    public Shop Shop => _shop ??= new(this);

    /// <summary>The temple the party may be inside.</summary>
    public Temple Temple => _temple ??= new(this);

    /// <summary>The trainer the party may be with.</summary>
    public Trainer Trainer => _trainer ??= new(this);

    /// <summary>The tavern the party may be inside, and its roster and stranded members.</summary>
    public Tavern Tavern => _tavern ??= new(this);
}
