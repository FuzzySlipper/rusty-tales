using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;

namespace RustyTales.Core.Campaigns;

/// <summary>Spells (<see cref="SpellsDomain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private Spells? _spells;
    private SpellRewards? _spellRewards;

    /// <summary>Casting outside a fight.</summary>
    public Spells Spells => _spells ??= new(this);

    /// <summary>Spell reward events.</summary>
    internal SpellRewards SpellRewards => _spellRewards ??= new(this);
}
