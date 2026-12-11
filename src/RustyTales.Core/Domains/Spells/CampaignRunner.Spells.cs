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

    // OnMapCombat (kernel track, 11560) asks this when a member casts on the map.
    // Casting a spell on the map during an on-map fight is OnMapCombat's.
    internal bool CastOnMap(int member, Character caster, Definition spell, string? targetToken, DiceRoller dice, List<PlayFact> facts)
    {
        return TryCastOnMapSpell(member, caster, spell, targetToken, dice, facts);
    }

    private string? FieldSpellProblem(Character character, Definition spell) => Spells.FieldSpellProblem(character, spell);
}
